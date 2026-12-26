import Foundation
import os

/// Real-time safe PCM ring buffer for iOS CoreAudio playback.
/// - Uses Apple's OSAllocatedUnfairLock (stable heap lock storage on iOS 16+ / macOS 13+)
/// - Zero heap allocations on the CoreAudio RT render thread (`readRealtimeFloat` reads directly into float pointers)
/// - Zero heap allocations on USB audio ingest (`write(pcmData:)` decodes directly from raw bytes)
/// - Smooth 8-frame underrun/contention fade-to-zero, fast stall recovery (>2x highWatermark), and gentle 1-frame drift compensation
public final class PcmRingBuffer: @unchecked Sendable {
    private struct State {
        var buffer: [Int16]
        var lastOutputFrame: [Int16]
        var readFrame = 0
        var writeFrame = 0
        var bufferedFrames = 0
        var underrunCount = 0
        var overflowDropFrames = 0
        var driftDropCount = 0
        var driftInsertCount = 0
    }

    private let stateLock: OSAllocatedUnfairLock<State>
    public let capacityFrames: Int
    public let channels: Int
    public let targetFrames: Int
    public let lowWatermarkFrames: Int
    public let highWatermarkFrames: Int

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
        self.stateLock = OSAllocatedUnfairLock(initialState: State(
            buffer: Array(repeating: 0, count: capacityFrames * channels),
            lastOutputFrame: Array(repeating: 0, count: channels)
        ))
    }

    public var bufferedFrames: Int { stateLock.withLock { $0.bufferedFrames } }
    public var underrunCount: Int { stateLock.withLock { $0.underrunCount } }
    public var overflowDropFrames: Int { stateLock.withLock { $0.overflowDropFrames } }
    public var driftDropCount: Int { stateLock.withLock { $0.driftDropCount } }
    public var driftInsertCount: Int { stateLock.withLock { $0.driftInsertCount } }

    public func clear() {
        stateLock.withLock { s in
            s.readFrame = 0
            s.writeFrame = 0
            s.bufferedFrames = 0
            for ch in 0..<channels { s.lastOutputFrame[ch] = 0 }
        }
    }

    public func write(interleavedSamples: [Int16]) {
        guard !interleavedSamples.isEmpty else { return }
        precondition(interleavedSamples.count % channels == 0)

        let totalIncomingFrames = interleavedSamples.count / channels
        stateLock.withLock { s in
            var incomingFrames = totalIncomingFrames
            var srcStartSample = 0

            if incomingFrames >= capacityFrames {
                let skipFrames = incomingFrames - capacityFrames
                s.overflowDropFrames += skipFrames + s.bufferedFrames
                s.readFrame = 0
                s.writeFrame = 0
                s.bufferedFrames = 0
                srcStartSample = skipFrames * channels
                incomingFrames = capacityFrames
            } else if s.bufferedFrames + incomingFrames > capacityFrames {
                let drop = (s.bufferedFrames + incomingFrames) - capacityFrames
                s.readFrame = (s.readFrame + drop) % capacityFrames
                s.bufferedFrames -= drop
                s.overflowDropFrames += drop
            }

            let firstFrames = min(incomingFrames, capacityFrames - s.writeFrame)
            let firstSamples = firstFrames * channels
            let dstStart = s.writeFrame * channels
            for i in 0..<firstSamples {
                s.buffer[dstStart + i] = interleavedSamples[srcStartSample + i]
            }

            let remFrames = incomingFrames - firstFrames
            if remFrames > 0 {
                let remSamples = remFrames * channels
                for i in 0..<remSamples {
                    s.buffer[i] = interleavedSamples[srcStartSample + firstSamples + i]
                }
            }

            s.writeFrame = (s.writeFrame + incomingFrames) % capacityFrames
            s.bufferedFrames += incomingFrames
        }
    }

    /// Zero-allocation ingest directly from raw little-endian Int16 PCM Data.
    public func write(pcmData: Data) {
        guard !pcmData.isEmpty, pcmData.count % (channels * 2) == 0 else { return }
        let totalIncomingFrames = pcmData.count / (channels * 2)

        pcmData.withUnsafeBytes { raw in
            let bytes = raw.bindMemory(to: UInt8.self)
            stateLock.withLock { s in
                var incomingFrames = totalIncomingFrames
                var srcStartSample = 0

                if incomingFrames >= capacityFrames {
                    let skipFrames = incomingFrames - capacityFrames
                    s.overflowDropFrames += skipFrames + s.bufferedFrames
                    s.readFrame = 0
                    s.writeFrame = 0
                    s.bufferedFrames = 0
                    srcStartSample = skipFrames * channels
                    incomingFrames = capacityFrames
                } else if s.bufferedFrames + incomingFrames > capacityFrames {
                    let drop = (s.bufferedFrames + incomingFrames) - capacityFrames
                    s.readFrame = (s.readFrame + drop) % capacityFrames
                    s.bufferedFrames -= drop
                    s.overflowDropFrames += drop
                }

                @inline(__always)
                func readSample(_ sampleIdx: Int) -> Int16 {
                    let bIdx = sampleIdx * 2
                    let lo = UInt16(bytes[bIdx])
                    let hi = UInt16(bytes[bIdx + 1]) << 8
                    return Int16(bitPattern: lo | hi)
                }

                let firstFrames = min(incomingFrames, capacityFrames - s.writeFrame)
                let firstSamples = firstFrames * channels
                let dstStart = s.writeFrame * channels
                for i in 0..<firstSamples {
                    s.buffer[dstStart + i] = readSample(srcStartSample + i)
                }

                let remFrames = incomingFrames - firstFrames
                if remFrames > 0 {
                    let remSamples = remFrames * channels
                    for i in 0..<remSamples {
                        s.buffer[i] = readSample(srcStartSample + firstSamples + i)
                    }
                }

                s.writeFrame = (s.writeFrame + incomingFrames) % capacityFrames
                s.bufferedFrames += incomingFrames
            }
        }
    }

    /// Blocking read for deterministic tests or non-RT callers.
    public func read(into destination: inout [Int16]) {
        guard !destination.isEmpty else { return }
        precondition(destination.count % channels == 0)
        stateLock.withLock { s in
            readLocked(state: &s, into: &destination)
        }
    }

    /// Non-blocking, ZERO-ALLOCATION real-time read for AVAudioSourceNode render callback.
    /// Reads directly from the ring buffer into CoreAudio's left/right float pointers.
    @discardableResult
    public func readRealtimeFloat(left: UnsafeMutablePointer<Float>, right: UnsafeMutablePointer<Float>, frameCount: Int) -> Bool {
        guard frameCount > 0 else { return false }
        guard channels == 2 else {
            for f in 0..<frameCount {
                left[f] = 0
                right[f] = 0
            }
            return false
        }

        let acquired = stateLock.withLockIfAvailable { s in
            // Fast stall recovery if a USB burst pushed latency past 2x high watermark.
            let fastTrimThreshold = highWatermarkFrames * 2
            if highWatermarkFrames > 0 &&
               s.bufferedFrames > fastTrimThreshold &&
               s.bufferedFrames > frameCount + targetFrames {
                let excess = s.bufferedFrames - (frameCount + targetFrames)
                s.readFrame = (s.readFrame + excess) % capacityFrames
                s.bufferedFrames -= excess
                s.driftDropCount += excess
            }

            let scale: Float = 1.0 / 32768.0
            let dropOne = s.bufferedFrames > highWatermarkFrames && s.bufferedFrames >= frameCount + 1
            let insertOne = !dropOne && s.bufferedFrames > 0 && s.bufferedFrames < lowWatermarkFrames && frameCount >= 2 && s.bufferedFrames >= frameCount - 1

            var outIdx = 0
            if insertOne {
                let realFrames = frameCount - 1
                readStereoRealFramesToFloat(state: &s, left: left, right: right, count: realFrames, scale: scale)
                left[realFrames] = Float(s.lastOutputFrame[0]) * scale
                right[realFrames] = Float(s.lastOutputFrame[1]) * scale
                s.driftInsertCount += 1
                return
            }

            let avail = min(frameCount, s.bufferedFrames)
            if avail > 0 {
                readStereoRealFramesToFloat(state: &s, left: left, right: right, count: avail, scale: scale)
                outIdx = avail
            }

            if dropOne {
                s.readFrame = (s.readFrame + 1) % capacityFrames
                s.bufferedFrames -= 1
                s.driftDropCount += 1
            }

            if outIdx < frameCount {
                s.underrunCount += 1
                let missing = frameCount - outIdx
                let fadeFrames = 8
                let lastL = Float(s.lastOutputFrame[0]) * scale
                let lastR = Float(s.lastOutputFrame[1]) * scale
                for f in 0..<missing {
                    let dst = outIdx + f
                    if f < fadeFrames - 1 {
                        let gain = Float(fadeFrames - 1 - f) / Float(fadeFrames)
                        left[dst] = lastL * gain
                        right[dst] = lastR * gain
                    } else {
                        left[dst] = 0
                        right[dst] = 0
                    }
                }

                if missing >= fadeFrames {
                    s.lastOutputFrame[0] = 0
                    s.lastOutputFrame[1] = 0
                } else {
                    s.lastOutputFrame[0] = Int16(max(-32768, min(32767, Int(roundf(left[frameCount - 1] * 32768.0)))))
                    s.lastOutputFrame[1] = Int16(max(-32768, min(32767, Int(roundf(right[frameCount - 1] * 32768.0)))))
                }
            }
        }

        if acquired == nil {
            for f in 0..<frameCount {
                left[f] = 0
                right[f] = 0
            }
            return false
        }
        return true
    }

    private func readStereoRealFramesToFloat(
        state s: inout State,
        left: UnsafeMutablePointer<Float>,
        right: UnsafeMutablePointer<Float>,
        count: Int,
        scale: Float
    ) {
        let firstFrames = min(count, capacityFrames - s.readFrame)
        var srcIdx = s.readFrame * 2
        for f in 0..<firstFrames {
            left[f] = Float(s.buffer[srcIdx]) * scale
            right[f] = Float(s.buffer[srcIdx + 1]) * scale
            srcIdx += 2
        }

        let remFrames = count - firstFrames
        if remFrames > 0 {
            srcIdx = 0
            for f in 0..<remFrames {
                left[firstFrames + f] = Float(s.buffer[srcIdx]) * scale
                right[firstFrames + f] = Float(s.buffer[srcIdx + 1]) * scale
                srcIdx += 2
            }
        }

        let lastFrameIdx = (s.readFrame + count - 1) % capacityFrames
        s.lastOutputFrame[0] = s.buffer[lastFrameIdx * 2]
        s.lastOutputFrame[1] = s.buffer[lastFrameIdx * 2 + 1]
        s.readFrame = (s.readFrame + count) % capacityFrames
        s.bufferedFrames -= count
    }

    private func readLocked(state s: inout State, into dest: inout [Int16]) {
        let requestedFrames = dest.count / channels

        let fastTrimThreshold = highWatermarkFrames * 2
        if highWatermarkFrames > 0 &&
           s.bufferedFrames > fastTrimThreshold &&
           s.bufferedFrames > requestedFrames + targetFrames {
            let excess = s.bufferedFrames - (requestedFrames + targetFrames)
            s.readFrame = (s.readFrame + excess) % capacityFrames
            s.bufferedFrames -= excess
            s.driftDropCount += excess
        }

        let dropOne = s.bufferedFrames > highWatermarkFrames && s.bufferedFrames >= requestedFrames + 1
        let insertOne = !dropOne && s.bufferedFrames > 0 && s.bufferedFrames < lowWatermarkFrames && requestedFrames >= 2 && s.bufferedFrames >= requestedFrames - 1

        if insertOne {
            let realFrames = requestedFrames - 1
            readRealFramesLocked(state: &s, into: &dest, frameCount: realFrames)
            let lastBase = realFrames * channels
            for ch in 0..<channels {
                dest[lastBase + ch] = s.lastOutputFrame[ch]
            }
            s.driftInsertCount += 1
            return
        }

        let avail = min(requestedFrames, s.bufferedFrames)
        if avail > 0 {
            readRealFramesLocked(state: &s, into: &dest, frameCount: avail)
        }

        if dropOne {
            s.readFrame = (s.readFrame + 1) % capacityFrames
            s.bufferedFrames -= 1
            s.driftDropCount += 1
        }

        if avail < requestedFrames {
            s.underrunCount += 1
            let missing = requestedFrames - avail
            let fadeFrames = 8
            for f in 0..<missing {
                let destBase = (avail + f) * channels
                if f < fadeFrames - 1 {
                    let scale = Float(fadeFrames - 1 - f) / Float(fadeFrames)
                    for ch in 0..<channels {
                        dest[destBase + ch] = Int16(roundf(Float(s.lastOutputFrame[ch]) * scale))
                    }
                } else {
                    for ch in 0..<channels {
                        dest[destBase + ch] = 0
                    }
                }
            }

            if missing >= fadeFrames {
                for ch in 0..<channels { s.lastOutputFrame[ch] = 0 }
            } else {
                let lastBase = (requestedFrames - 1) * channels
                for ch in 0..<channels {
                    s.lastOutputFrame[ch] = dest[lastBase + ch]
                }
            }
        }
    }

    private func readRealFramesLocked(state s: inout State, into dest: inout [Int16], frameCount: Int) {
        let firstFrames = min(frameCount, capacityFrames - s.readFrame)
        let firstSamples = firstFrames * channels
        let srcStart = s.readFrame * channels
        for i in 0..<firstSamples {
            dest[i] = s.buffer[srcStart + i]
        }

        let remFrames = frameCount - firstFrames
        if remFrames > 0 {
            let remSamples = remFrames * channels
            for i in 0..<remSamples {
                dest[firstSamples + i] = s.buffer[i]
            }
        }

        s.readFrame = (s.readFrame + frameCount) % capacityFrames
        s.bufferedFrames -= frameCount

        let lastBase = (frameCount - 1) * channels
        for ch in 0..<channels {
            s.lastOutputFrame[ch] = dest[lastBase + ch]
        }
    }
}
