import AVFoundation
import Foundation
import HearingAidsCore
import os

struct AudioTelemetryUpdate: Sendable {
    let routeName: String
    let bluetoothProfile: BluetoothProfileState
    let sessionCategory: AudioSessionCategoryState
    let audioSharingLikely: Bool
    let statusHint: String
    let hfpMonoWarning: Bool
}

/// Per-tap isolated mic capture pipeline so CoreAudio's capture thread never races
/// with controlQueue engine teardowns or emits stale frames after muting (fixes C2).
private final class MicTapPipeline: @unchecked Sendable {
    private let lock = OSAllocatedUnfairLock(initialState: false) // cancelled flag
    private let converter: AVAudioConverter
    private let inputFormat: AVAudioFormat
    private let targetFormat: AVAudioFormat
    private let onFrameReady: (Data) -> Void
    private var accumulator: [Int16] = []

    init?(inputFormat: AVAudioFormat, targetFormat: AVAudioFormat, onFrameReady: @escaping (Data) -> Void) {
        guard let conv = AVAudioConverter(from: inputFormat, to: targetFormat) else { return nil }
        self.converter = conv
        self.inputFormat = inputFormat
        self.targetFormat = targetFormat
        self.onFrameReady = onFrameReady
        self.accumulator.reserveCapacity(ProtocolConstants.upFrameSamples * 2)
    }

    func cancel() {
        lock.withLock { $0 = true }
    }

    func process(buffer: AVAudioPCMBuffer) {
        let isCancelled = lock.withLock { $0 }
        guard !isCancelled else { return }

        // Guard against transient HFP 8 <-> 16 kHz format shifts mid-callback.
        guard buffer.format.sampleRate == inputFormat.sampleRate,
              buffer.format.channelCount == inputFormat.channelCount,
              buffer.frameLength > 0 else {
            return
        }

        let ratio = targetFormat.sampleRate / buffer.format.sampleRate
        let outCapacity = AVAudioFrameCount(ceil(Double(buffer.frameLength) * ratio)) + 32
        guard let convertedBuffer = AVAudioPCMBuffer(pcmFormat: targetFormat, frameCapacity: outCapacity) else {
            return
        }

        var consumed = false
        var error: NSError?
        let status = converter.convert(to: convertedBuffer, error: &error) { _, outStatus in
            if consumed {
                outStatus.pointee = .noDataNow
                return nil
            }
            consumed = true
            outStatus.pointee = .haveData
            return buffer
        }

        if status == .error || error != nil {
            converter.reset()
            return
        }

        guard convertedBuffer.frameLength > 0,
              let int16Channel = convertedBuffer.int16ChannelData?[0] else {
            return
        }

        let count = Int(convertedBuffer.frameLength)
        for i in 0..<count {
            accumulator.append(int16Channel[i])
        }

        let chunkSamples = ProtocolConstants.upFrameSamples // 480 samples = 10 ms mono
        while accumulator.count >= chunkSamples {
            let stillCancelled = lock.withLock { $0 }
            if stillCancelled { return }

            var pcmData = Data(capacity: chunkSamples * 2)
            for i in 0..<chunkSamples {
                var le = accumulator[i].littleEndian
                withUnsafeBytes(of: &le) { pcmData.append(contentsOf: $0) }
            }
            accumulator.removeFirst(chunkSamples)
            onFrameReady(pcmData)
        }
    }
}

/// Manages iOS AVAudioSession & AVAudioEngine on a dedicated serial control queue:
/// - Activates ONLY while USB-connected (deactivates cleanly on standby so Audio Sharing & other apps are never blocked)
/// - Zero-alloc AVAudioSourceNode pulling from PcmRingBuffer
/// - Decision 1A transitions with isolated setPreferredInput / setCategory / setActive error handling (fixes C3)
/// - Per-tap MicTapPipeline eliminating tap-thread teardown races (fixes C2)
/// - Observes AVAudioEngineConfigurationChange, routeChangeNotification (filtering self category changes), and interruptionNotification
final class AudioEngineService {
    private let controlQueue = DispatchQueue(label: "com.hearingaids.audio.control", qos: .userInitiated)
    private let ringBuffer = PcmRingBuffer(
        capacityFrames: 9600,     // 200 ms @ 48 kHz stereo
        channels: 2,
        targetFrames: 960,        // 20 ms target
        lowWatermarkFrames: 480,  // 10 ms low watermark
        highWatermarkFrames: 1920 // 40 ms high watermark
    )

    private var engine: AVAudioEngine?
    private var sourceNode: AVAudioSourceNode?
    private var activeMicPipeline: MicTapPipeline?
    private var hasMicTapInstalled = false

    private let micTargetFormat = AVAudioFormat(
        commonFormat: .pcmFormatInt16,
        sampleRate: Double(ProtocolConstants.defaultSampleRate),
        channels: 1,
        interleaved: true
    )!

    private var currentMicMode: MicMode = .iPhoneMic
    private var currentMicMuted = false
    private var isRunning = false
    private var observersInstalled = false
    private var lastErrorMessage: String?

    var onMicFrameReady: ((Data) -> Void)?
    var onTelemetryChanged: ((AudioTelemetryUpdate) -> Void)?

    func start(micMode: MicMode, micMuted: Bool) {
        controlQueue.async { [weak self] in
            guard let self else { return }
            self.currentMicMode = micMode
            self.currentMicMuted = micMuted
            self.isRunning = true
            self.installNotificationsLocked()
            self.reconfigureSessionAndEngineLocked()
        }
    }

    func updatePolicy(micMode: MicMode, micMuted: Bool) {
        controlQueue.async { [weak self] in
            guard let self else { return }
            let changed = (self.currentMicMode != micMode || self.currentMicMuted != micMuted)
            self.currentMicMode = micMode
            self.currentMicMuted = micMuted
            if self.isRunning && changed {
                self.reconfigureSessionAndEngineLocked()
            } else {
                self.publishTelemetryLocked()
            }
        }
    }

    func refreshRouteTelemetry() {
        controlQueue.async { [weak self] in
            self?.publishTelemetryLocked()
        }
    }

    func enqueueDownlinkPcm(_ pcmData: Data) {
        ringBuffer.write(pcmData: pcmData)
    }

    func stop() {
        controlQueue.async { [weak self] in
            guard let self else { return }
            self.isRunning = false
            self.teardownEngineLocked()
            self.ringBuffer.clear()
            try? AVAudioSession.sharedInstance().setActive(false, options: .notifyOthersOnDeactivation)
            self.publishTelemetryLocked()
        }
    }

    private func installNotificationsLocked() {
        guard !observersInstalled else { return }
        observersInstalled = true

        NotificationCenter.default.addObserver(
            self,
            selector: #selector(handleRouteChange(_:)),
            name: AVAudioSession.routeChangeNotification,
            object: AVAudioSession.sharedInstance()
        )
        NotificationCenter.default.addObserver(
            self,
            selector: #selector(handleInterruption(_:)),
            name: AVAudioSession.interruptionNotification,
            object: AVAudioSession.sharedInstance()
        )
        NotificationCenter.default.addObserver(
            self,
            selector: #selector(handleEngineConfigurationChange(_:)),
            name: .AVAudioEngineConfigurationChange,
            object: nil
        )
    }

    @objc private func handleRouteChange(_ notification: Notification) {
        let reasonRaw = notification.userInfo?[AVAudioSessionRouteChangeReasonKey] as? UInt
        let reason = reasonRaw.flatMap(AVAudioSession.RouteChangeReason.init(rawValue:))

        controlQueue.async { [weak self] in
            guard let self, self.isRunning else { return }
            // Ignore self-triggered category changes to avoid feedback loops.
            if reason == .categoryChange {
                self.publishTelemetryLocked()
                return
            }

            let plan = AudioSessionPolicy.resolve(micMode: self.currentMicMode, micMuted: self.currentMicMuted)
            if plan.preferBuiltInMic {
                self.selectBuiltInMicLocked()
            }

            if self.engine?.isRunning != true {
                self.reconfigureSessionAndEngineLocked()
            } else {
                self.publishTelemetryLocked()
            }
        }
    }

    @objc private func handleEngineConfigurationChange(_ notification: Notification) {
        controlQueue.async { [weak self] in
            guard let self, self.isRunning else { return }
            // Rebuild engine cleanly when hardware route or HFP 8/16 kHz sample rate changes.
            self.reconfigureSessionAndEngineLocked()
        }
    }

    @objc private func handleInterruption(_ notification: Notification) {
        guard let info = notification.userInfo,
              let typeRaw = info[AVAudioSessionInterruptionTypeKey] as? UInt,
              let type = AVAudioSession.InterruptionType(rawValue: typeRaw) else { return }

        let optionsRaw = info[AVAudioSessionInterruptionOptionKey] as? UInt ?? 0
        let shouldResume = AVAudioSession.InterruptionOptions(rawValue: optionsRaw).contains(.shouldResume)

        controlQueue.async { [weak self] in
            guard let self, self.isRunning else { return }
            switch type {
            case .began:
                self.teardownEngineLocked()
            case .ended:
                if shouldResume {
                    self.reconfigureSessionAndEngineLocked()
                }
            @unknown default:
                break
            }
        }
    }

    private func reconfigureSessionAndEngineLocked() {
        teardownEngineLocked()
        lastErrorMessage = nil

        let session = AVAudioSession.sharedInstance()
        var effectivePlan = AudioSessionPolicy.resolve(micMode: currentMicMode, micMuted: currentMicMuted)

        // If mic capture was requested but permission was denied, fall back to pure .playback so Audio Sharing still works.
        if effectivePlan.shouldCaptureMic && session.recordPermission == .denied {
            lastErrorMessage = "Mic permission denied in iOS Settings — using pure .playback."
            effectivePlan = AudioSessionPolicy.resolve(micMode: .off, micMuted: true)
        }

        // Apply category, preferred input, optional tuning, and setActive(true) independently (fixes C3).
        if effectivePlan.category == .playback {
            // Clear preferred input BEFORE leaving .playAndRecord so it never throws under .playback.
            try? session.setPreferredInput(nil)
            do {
                try session.setCategory(.playback, mode: .default, options: [])
            } catch {
                lastErrorMessage = "Audio session .playback error: \(error.localizedDescription)"
            }
        } else {
            var opts: AVAudioSession.CategoryOptions = [.defaultToSpeaker]
            if effectivePlan.allowBluetoothA2DP {
                opts.insert(.allowBluetoothA2DP)
            }
            if effectivePlan.allowBluetoothHfp {
                opts.insert(.allowBluetooth)
            }
            do {
                try session.setCategory(.playAndRecord, mode: .default, options: opts)
            } catch {
                lastErrorMessage = "Audio session .playAndRecord error: \(error.localizedDescription)"
            }
        }

        // Optional latency/sample-rate tuning must never abort setActive(true).
        try? session.setPreferredSampleRate(Double(ProtocolConstants.defaultSampleRate))
        try? session.setPreferredIOBufferDuration(0.005)

        do {
            try session.setActive(true, options: [])
        } catch {
            lastErrorMessage = "Audio session activate failed: \(error.localizedDescription)"
        }

        if effectivePlan.preferBuiltInMic {
            selectBuiltInMicLocked()
        }

        let newEngine = AVAudioEngine()
        let playbackFormat = AVAudioFormat(
            commonFormat: .pcmFormatFloat32,
            sampleRate: Double(ProtocolConstants.defaultSampleRate),
            channels: 2,
            interleaved: false
        )!

        let ring = self.ringBuffer
        let srcNode = AVAudioSourceNode(format: playbackFormat) { _, _, frameCount, audioBufferList -> OSStatus in
            let abl = UnsafeMutableAudioBufferListPointer(audioBufferList)
            guard abl.count >= 2,
                  let leftPtr = abl[0].mData?.assumingMemoryBound(to: Float.self),
                  let rightPtr = abl[1].mData?.assumingMemoryBound(to: Float.self)
            else {
                return noErr
            }

            ring.readRealtimeFloat(left: leftPtr, right: rightPtr, frameCount: Int(frameCount))
            return noErr
        }

        newEngine.attach(srcNode)
        newEngine.connect(srcNode, to: newEngine.mainMixerNode, format: playbackFormat)

        if effectivePlan.shouldCaptureMic {
            installMicTapIfPermittedLocked(on: newEngine)
        }

        do {
            newEngine.prepare()
            try newEngine.start()
            self.engine = newEngine
            self.sourceNode = srcNode
        } catch {
            newEngine.stop()
            lastErrorMessage = "AVAudioEngine failed to start: \(error.localizedDescription)"
        }

        publishTelemetryLocked()
    }

    private func installMicTapIfPermittedLocked(on engine: AVAudioEngine) {
        let session = AVAudioSession.sharedInstance()
        switch session.recordPermission {
        case .granted:
            break
        case .undetermined:
            session.requestRecordPermission { [weak self] granted in
                self?.controlQueue.async {
                    guard let self, self.isRunning else { return }
                    if !granted {
                        self.lastErrorMessage = "Mic permission denied — falling back to pure .playback."
                    }
                    self.reconfigureSessionAndEngineLocked()
                }
            }
            return
        case .denied:
            return
        @unknown default:
            return
        }

        let inputNode = engine.inputNode
        let hwFormat = inputNode.outputFormat(forBus: 0)
        guard hwFormat.sampleRate > 0, hwFormat.channelCount > 0 else { return }

        guard let pipeline = MicTapPipeline(
            inputFormat: hwFormat,
            targetFormat: micTargetFormat,
            onFrameReady: { [weak self] data in
                self?.onMicFrameReady?(data)
            }
        ) else {
            return
        }

        activeMicPipeline = pipeline
        // 128-frame floor keeps 8 kHz HFP tap latency at ~16 ms instead of 32 ms.
        let tapBufferFrames = AVAudioFrameCount(max(128, Int(hwFormat.sampleRate * 0.01)))
        inputNode.installTap(onBus: 0, bufferSize: tapBufferFrames, format: hwFormat) { buffer, _ in
            pipeline.process(buffer: buffer)
        }
        hasMicTapInstalled = true
    }

    private func selectBuiltInMicLocked() {
        let session = AVAudioSession.sharedInstance()
        guard let builtIn = session.availableInputs?.first(where: { $0.portType == .builtInMic }) else {
            return
        }
        try? session.setPreferredInput(builtIn)
    }

    private func teardownEngineLocked() {
        activeMicPipeline?.cancel()
        activeMicPipeline = nil

        if let eng = engine {
            if hasMicTapInstalled {
                eng.inputNode.removeTap(onBus: 0)
                hasMicTapInstalled = false
            }
            eng.stop()
        }
        engine = nil
        sourceNode = nil
    }

    private func publishTelemetryLocked() {
        let session = AVAudioSession.sharedInstance()
        let outputs = session.currentRoute.outputs
        let portTypes = outputs.map { $0.portType.rawValue }
        let portNames = outputs.map { $0.portName }

        let classified = AudioSessionPolicy.classifyRoute(outputPortTypes: portTypes, outputPortNames: portNames)
        let plan = AudioSessionPolicy.resolve(micMode: currentMicMode, micMuted: currentMicMuted)
        let actualCategory: AudioSessionCategoryState = (session.category == .playback) ? .playback : .playAndRecord

        var hint = lastErrorMessage ?? plan.statusHint
        var hfpWarning = plan.hfpMonoWarning

        // Explicitly surface any unexpected HFP mono downgrade when user chose iPhone Mic stereo mode.
        if isRunning && currentMicMode == .iPhoneMic && !currentMicMuted && classified.profile == .hfp {
            hfpWarning = true
            hint = "WARNING: iOS routed Bluetooth to HFP mono instead of A2DP stereo. Tap Mute Mic or re-select headphones in Control Center."
        }

        let update = AudioTelemetryUpdate(
            routeName: classified.routeName,
            bluetoothProfile: classified.profile,
            sessionCategory: actualCategory,
            audioSharingLikely: classified.audioSharingLikely,
            statusHint: hint,
            hfpMonoWarning: hfpWarning
        )
        onTelemetryChanged?(update)
    }
}
