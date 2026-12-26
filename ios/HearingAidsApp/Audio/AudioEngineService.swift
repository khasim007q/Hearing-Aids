import AVFoundation
import Foundation
import HearingAidsCore

struct AudioTelemetryUpdate: Sendable {
    let routeName: String
    let bluetoothProfile: BluetoothProfileState
    let sessionCategory: AudioSessionCategoryState
    let audioSharingLikely: Bool
    let statusHint: String
    let hfpMonoWarning: Bool
}

/// Manages iOS AVAudioSession & AVAudioEngine on a dedicated serial control queue:
/// - Plays 48 kHz stereo PCM via AVAudioSourceNode pulling from non-blocking PcmRingBuffer
/// - Applies Decision 1A cleanly (.playback when Mic Off or Mic Muted; .playAndRecord+A2DP+builtInMic for iPhone Mic; HFP for Headphone Mic)
/// - Converts arbitrary hardware mic sample rates (including 8/16 kHz HFP!) into 48 kHz mono 16-bit PCM frames via AVAudioConverter
final class AudioEngineService {
    private let controlQueue = DispatchQueue(label: "com.hearingaids.audio.control", qos: .userInitiated)
    private let ringBuffer = PcmRingBuffer(
        capacityFrames: 9600,     // 200 ms @ 48 kHz stereo
        channels: 2,
        targetFrames: 960,        // 20 ms target
        lowWatermarkFrames: 480,  // 10 ms low watermark
        highWatermarkFrames: 1680 // 35 ms high watermark
    )

    private var engine: AVAudioEngine?
    private var sourceNode: AVAudioSourceNode?
    private var micConverter: AVAudioConverter?
    private var micAccumulator: [Int16] = []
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

    var onMicFrameReady: ((Data) -> Void)?
    var onTelemetryChanged: ((AudioTelemetryUpdate) -> Void)?

    init() {
        micAccumulator.reserveCapacity(ProtocolConstants.upFrameSamples * 2)
    }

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

    func enqueueDownlinkPcm(_ pcmData: Data) {
        ringBuffer.write(pcmData: pcmData)
    }

    func stop() {
        controlQueue.async { [weak self] in
            guard let self else { return }
            self.isRunning = false
            self.teardownEngineLocked()
            self.ringBuffer.clear()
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
    }

    @objc private func handleRouteChange(_ notification: Notification) {
        controlQueue.async { [weak self] in
            guard let self, self.isRunning else { return }
            let plan = AudioSessionPolicy.resolve(micMode: self.currentMicMode, micMuted: self.currentMicMuted)
            if plan.preferBuiltInMic {
                self.selectBuiltInMicLocked()
            }
            // If engine stopped due to sample-rate / route shift (e.g., AirPods <-> Beats / Audio Sharing), restart cleanly.
            if self.engine?.isRunning != true {
                self.reconfigureSessionAndEngineLocked()
            } else {
                self.publishTelemetryLocked()
            }
        }
    }

    @objc private func handleInterruption(_ notification: Notification) {
        guard let info = notification.userInfo,
              let typeRaw = info[AVAudioSessionInterruptionTypeKey] as? UInt,
              let type = AVAudioSession.InterruptionType(rawValue: typeRaw) else { return }

        controlQueue.async { [weak self] in
            guard let self, self.isRunning else { return }
            switch type {
            case .began:
                self.teardownEngineLocked()
            case .ended:
                self.reconfigureSessionAndEngineLocked()
            @unknown default:
                break
            }
        }
    }

    private func reconfigureSessionAndEngineLocked() {
        teardownEngineLocked()

        let plan = AudioSessionPolicy.resolve(micMode: currentMicMode, micMuted: currentMicMuted)
        let session = AVAudioSession.sharedInstance()

        do {
            if plan.category == .playback {
                // Pure .playback guarantees native iOS Audio Sharing (AirPods Pro 2 + Beats Studio 3) & Spatial Audio.
                try session.setCategory(.playback, mode: .default, options: [])
                try session.setPreferredInput(nil)
            } else {
                var opts: AVAudioSession.CategoryOptions = [.defaultToSpeaker]
                if plan.allowBluetoothA2DP {
                    opts.insert(.allowBluetoothA2DP)
                }
                if plan.allowBluetoothHfp {
                    opts.insert(.allowBluetooth)
                }
                try session.setCategory(.playAndRecord, mode: .default, options: opts)
            }

            try session.setPreferredSampleRate(Double(ProtocolConstants.defaultSampleRate))
            try session.setPreferredIOBufferDuration(0.005)
            try session.setActive(true, options: [])

            if plan.preferBuiltInMic {
                selectBuiltInMicLocked()
            }
        } catch {
            // Keep running best-effort and expose telemetry.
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

        if plan.shouldCaptureMic {
            installMicTapIfPermittedLocked(on: newEngine)
        }

        do {
            newEngine.prepare()
            try newEngine.start()
            self.engine = newEngine
            self.sourceNode = srcNode
        } catch {
            newEngine.stop()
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
                guard granted else { return }
                self?.controlQueue.async {
                    guard let self, self.isRunning else { return }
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

        micConverter = AVAudioConverter(from: hwFormat, to: micTargetFormat)
        micAccumulator.removeAll(keepingCapacity: true)

        let tapBufferFrames = AVAudioFrameCount(max(256, Int(hwFormat.sampleRate * 0.01)))
        inputNode.installTap(onBus: 0, bufferSize: tapBufferFrames, format: hwFormat) { [weak self] buffer, _ in
            self?.processIncomingMicBuffer(buffer)
        }
    }

    private func processIncomingMicBuffer(_ inputBuffer: AVAudioPCMBuffer) {
        guard let converter = micConverter else { return }

        let ratio = micTargetFormat.sampleRate / inputBuffer.format.sampleRate
        let outCapacity = AVAudioFrameCount(ceil(Double(inputBuffer.frameLength) * ratio)) + 32
        guard let convertedBuffer = AVAudioPCMBuffer(pcmFormat: micTargetFormat, frameCapacity: outCapacity) else {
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
            return inputBuffer
        }

        guard status != .error, error == nil, convertedBuffer.frameLength > 0,
              let int16Channel = convertedBuffer.int16ChannelData?[0] else {
            return
        }

        let count = Int(convertedBuffer.frameLength)
        for i in 0..<count {
            micAccumulator.append(int16Channel[i])
        }

        let chunkSamples = ProtocolConstants.upFrameSamples // 480 samples = 10 ms mono
        while micAccumulator.count >= chunkSamples {
            var pcmData = Data(capacity: chunkSamples * 2)
            for i in 0..<chunkSamples {
                var le = micAccumulator[i].littleEndian
                withUnsafeBytes(of: &le) { pcmData.append(contentsOf: $0) }
            }
            micAccumulator.removeFirst(chunkSamples)
            onMicFrameReady?(pcmData)
        }
    }

    private func selectBuiltInMicLocked() {
        let session = AVAudioSession.sharedInstance()
        guard let builtIn = session.availableInputs?.first(where: { $0.portType == .builtInMic }) else {
            return
        }
        try? session.setPreferredInput(builtIn)
    }

    private func teardownEngineLocked() {
        if let eng = engine {
            eng.inputNode.removeTap(onBus: 0)
            eng.stop()
        }
        engine = nil
        sourceNode = nil
        micConverter = nil
        micAccumulator.removeAll(keepingCapacity: true)
    }

    private func publishTelemetryLocked() {
        let session = AVAudioSession.sharedInstance()
        let outputs = session.currentRoute.outputs
        let portTypes = outputs.map { $0.portType.rawValue }
        let portNames = outputs.map { $0.portName }

        let classified = AudioSessionPolicy.classifyRoute(outputPortTypes: portTypes, outputPortNames: portNames)
        let plan = AudioSessionPolicy.resolve(micMode: currentMicMode, micMuted: currentMicMuted)
        let actualCategory: AudioSessionCategoryState = (session.category == .playback) ? .playback : .playAndRecord

        let update = AudioTelemetryUpdate(
            routeName: classified.routeName,
            bluetoothProfile: classified.profile,
            sessionCategory: actualCategory,
            audioSharingLikely: classified.audioSharingLikely,
            statusHint: plan.statusHint,
            hfpMonoWarning: plan.hfpMonoWarning
        )
        onTelemetryChanged?(update)
    }
}
