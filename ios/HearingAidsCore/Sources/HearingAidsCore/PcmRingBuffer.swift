import Foundation
import os.lock

/// Low-latency PCM ring buffer for iOS CoreAudio playback.
/// Uses os_unfair_lock with non-blocking tryLock on the real-time audio render callback
/// so the CoreAudio IO thread never blocks on network/session writes.
public final class PcmRingBuffer: @unchecked Sendable {
    private var lock = os_unfair_lock_s()
    private var buffer: [Int16]
    private var lastOutputFrame: [Int16]

    public let capacityFrames: Int
    public let channels: Int
    public let targetFrames: Int
    public let lowWatermarkFrames: Int
    public let highWatermarkFrames: Int

    private var readFrame = 0
    private var writeFrame = 0
    private var _bufferedFrames = 0

    public private(set) var underrunCount: Int = 0
    public private(set) var overflowDropFrames: Int = 0
    public private(set) var driftDropCount: Int = 0
    public private(set) var driftInsertCount: Int = 0

    public init(
        capacityFrames: Int,
        channels: Int,
        targetFrames: Int,
        lowWatermarkFrames: Int,
        highWatermarkFrames: Int
    ) {
        precondition(capacityFrames > 0 && channels > 0)
        precondition(0 <= lowWatermarkFrames && lowWatermarkFrames <= highWatermarkFrames && highWatermarkFrames <= capacityFrames)
        self.capacityFrames = capacityFrames
        self.channels = channels
        self.targetFrames = min(max(targetFrames, lowWatermarkFrames), highWatermarkFrames)
        self.lowWatermarkFrames = lowWatermarkFrames
        self.highWatermarkFrames = highWatermarkFrames
        self.buffer = Array(repeating: 0, count: capacityFrames * channels)
        self.lastOutputFrame = Array(repeating: 0, count: channels)
    }

    public var bufferedFrames: Int {
        os_unfair_lock_lock(&lock)
        defer { os_unfair_lock_unlock(&lock) }
        return _bufferedFrames
    }

    public func clear() {
        os_unfair_lock_lock(&lock)
        defer { os_unfair_lock_unlock(&lock) }
        readFrame = 0
        writeFrame = 0
        _bufferedFrames = 0
        for ch in 0..<channels { lastOutputFrame[ch] = 0 }
    }

    public func write(interleavedSamples: [Int16]) {
        guard !interleavedSamples.isEmpty else { return }
        precondition(interleavedSamples.count % channels == 0)

        var incomingFrames = interleavedSamples.count / channels
        var srcStartSample = 0

        os_unfair_lock_lock(&lock)
        defer { os_unfair_lock_unlock(&lock) }

        if incomingFrames >= capacityFrames {
            let skipFrames = incomingFrames - capacityFrames
            overflowDropFrames += skipFrames + _bufferedFrames
            readFrame = 0
            writeFrame = 0
            _bufferedFrames = 0
            srcStartSample = skipFrames * channels
            incomingFrames = capacityFrames
        } else if _bufferedFrames + incomingFrames > capacityFrames {
            let drop = (_bufferedFrames + incomingFrames) - capacityFrames
            readFrame = (readFrame + drop) % capacityFrames
            _bufferedFrames -= drop
            overflowDropFrames += drop
        }

        let firstFrames = min(incomingFrames, capacityFrames - writeFrame)
        let firstSamples = firstFrames * channels
        let dstStart = writeFrame * channels
        for i in 0..<firstSamples {
            buffer[dstStart + i] = interleavedSamples[srcStartSample + i]
        }

        let remFrames = incomingFrames - firstFrames
        if remFrames > 0 {
            let remSamples = remFrames * channels
            for i in 0..<remSamples {
                buffer[i] = interleavedSamples[srcStartSample + firstSamples + i]
            }
        }

        writeFrame = (writeFrame + incomingFrames) % capacityFrames
        _bufferedFrames += incomingFrames
    }

    public func write(pcmData: Data) {
        guard !pcmData.isEmpty, pcmData.count % (channels * 2) == 0 else { return }
        let sampleCount = pcmData.count / 2
        var samples = [Int16](repeating: 0, count: sampleCount)
        pcmData.withUnsafeBytes { raw in
            let bytes = raw.bindMemory(to: UInt8.self)
            for i in 0..<sampleCount {
                let lo = UInt16(bytes[i * 2])
                let hi = UInt16(bytes[i * 2 + 1]) << 8
                samples[i] = Int16(bitPattern: lo | hi)
            }
        }
        write(interleavedSamples: samples)
    }

    /// Blocking read for deterministic tests or non-RT callers.
    public func read(into destination: inout [Int16]) {
        os_unfair_lock_lock(&lock)
        defer { os_unfair_lock_unlock(&lock) }
        readLocked(into: &destination)
    }

    /// Non-blocking real-time read for AVAudioSourceNode render callback.
    /// Returns false if lock was contended (fills silence cleanly without blocking CoreAudio).
    @discardableResult
    public func readRealtimeFloat(left: UnsafeMutablePointer<Float>, right: UnsafeMutablePointer<Float>, frameCount: Int) -> Bool {
        guard channels == 2, frameCount > 0 else { return false }
        guard os_unfair_lock_trylock(&lock) else {
            for f in 0..<frameCount {
                left[f] = 0
                right[f] = 0
            }
            return false
        }
        defer { os_unfair_lock_unlock(&lock) }

        var temp = [Int16](repeating: 0, count: frameCount * 2)
        readLocked(into: &temp)
        let scale: Float = 1.0 / 32768.0
        for f in 0..<frameCount {
            left[f] = Float(temp[f * 2]) * scale
            right[f] = Float(temp[f * 2 + 1]) * scale
        }
        return true
    }

    private func readLocked(into dest: inout [Int16]) {
        guard !dest.isEmpty else { return }
        precondition(dest.count % channels == 0)
        let requestedFrames = dest.count / channels

        let dropOne = _bufferedFrames > highWatermarkFrames && _bufferedFrames >= requestedFrames + 1
        let insertOne = !dropOne && _bufferedFrames > 0 && _bufferedFrames < lowWatermarkFrames && requestedFrames >= 2 && _bufferedFrames >= requestedFrames - 1

        if insertOne {
            let realFrames = requestedFrames - 1
            readRealFramesLocked(into: &dest, frameCount: realFrames)
            let lastBase = realFrames * channels
            for ch in 0..<channels {
                dest[lastBase + ch] = lastOutputFrame[ch]
            }
            driftInsertCount += 1
            return
        }

        let avail = min(requestedFrames, _bufferedFrames)
        if avail > 0 {
            readRealFramesLocked(into: &dest, frameCount: avail)
        }

        if dropOne {
            readFrame = (readFrame + 1) % capacityFrames
            _bufferedFrames -= 1
            driftDropCount += 1
        }

        if avail < requestedFrames {
            underrunCount += 1
            let missing = requestedFrames - avail
            let fadeFrames = 8
            for f in 0..<missing {
                let destBase = (avail + f) * channels
                if f < fadeFrames - 1 {
                    let scale = Float(fadeFrames - 1 - f) / Float(fadeFrames)
                    for ch in 0..<channels {
                        dest[destBase + ch] = Int16(roundf(Float(lastOutputFrame[ch]) * scale))
                    }
                } else {
                    for ch in 0..<channels {
                        dest[destBase + ch] = 0
                    }
                }
            }

            if missing >= fadeFrames {
                for ch in 0..<channels { lastOutputFrame[ch] = 0 }
            } else {
                let lastBase = (requestedFrames - 1) * channels
                for ch in 0..<channels {
                    lastOutputFrame[ch] = dest[lastBase + ch]
                }
            }
        }
    }

    private func readRealFramesLocked(into dest: inout [Int16], frameCount: Int) {
        let firstFrames = min(frameCount, capacityFrames - readFrame)
        let firstSamples = firstFrames * channels
        let srcStart = readFrame * channels
        for i in 0..<firstSamples {
            dest[i] = buffer[srcStart + i]
        }

        let remFrames = frameCount - firstFrames
        if remFrames > 0 {
            let remSamples = remFrames * channels
            for i in 0..<remSamples {
                dest[firstSamples + i] = buffer[i]
            }
        }

        readFrame = (readFrame + frameCount) % capacityFrames
        _bufferedFrames -= frameCount

        let lastBase = (frameCount - 1) * channels
        for ch in 0..<channels {
            lastOutputFrame[ch] = dest[lastBase + ch]
        }
    }
}
