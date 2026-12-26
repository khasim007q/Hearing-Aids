import Foundation
import SwiftUI
import UIKit
import HearingAidsCore

@MainActor
final class BridgeCoordinator: ObservableObject {
    @Published var isConnected = false
    @Published var connectionStatus = "Starting USB listener..."
    @Published var isGamingMode = false

    @Published var micMode: MicMode = .iPhoneMic
    @Published var micMuted = false
    @Published var gameGain: Double = 100
    @Published var chatGain: Double = 100
    @Published var masterGain: Double = 100

    @Published var routeName = "iPhone"
    @Published var bluetoothProfile: BluetoothProfileState = .unknown
    @Published var sessionCategory: AudioSessionCategoryState = .unknown
    @Published var audioSharingLikely = false
    @Published var statusHint = "Plug iPhone into Windows PC via Lightning USB."
    @Published var hfpMonoWarning = false
    @Published var controllerName = ""
    @Published var rumbleSummary = "Idle"

    private let usbService = UsbListenerService()
    private let audioService = AudioEngineService()
    private let gamepadService = GamepadService()
    private var hasStarted = false

    init() {
        wireCallbacks()
    }

    func start() {
        guard !hasStarted else { return }
        hasStarted = true
        // Do NOT start AVAudioEngine on standby (prevents orange mic dot & Audio Sharing lock before PC connects — fixes I7).
        audioService.refreshRouteTelemetry()
        gamepadService.start()
        usbService.start()
        updateIdleTimer()
    }

    func setMicMode(_ mode: MicMode) {
        guard micMode != mode else { return }
        micMode = mode
        audioService.updatePolicy(micMode: micMode, micMuted: micMuted)
        if isConnected { sendControlSync(telemetryOnly: false) }
    }

    func toggleMicMute() {
        micMuted.toggle()
        audioService.updatePolicy(micMode: micMode, micMuted: micMuted)
        if isConnected { sendControlSync(telemetryOnly: false) }
    }

    func setGameGainFromUser(_ value: Double) {
        let clamped = min(max(round(value), 0), 100)
        guard gameGain != clamped else { return }
        gameGain = clamped
        if isConnected { sendControlSync(telemetryOnly: false) }
    }

    func setChatGainFromUser(_ value: Double) {
        let clamped = min(max(round(value), 0), 100)
        guard chatGain != clamped else { return }
        chatGain = clamped
        if isConnected { sendControlSync(telemetryOnly: false) }
    }

    func setMasterGainFromUser(_ value: Double) {
        let clamped = min(max(round(value), 0), 100)
        guard masterGain != clamped else { return }
        masterGain = clamped
        if isConnected { sendControlSync(telemetryOnly: false) }
    }

    func setGamingMode(_ enabled: Bool) {
        isGamingMode = enabled
        updateIdleTimer()
    }

    private func wireCallbacks() {
        usbService.onConnectionStateChanged = { [weak self] connected, status in
            Task { @MainActor [weak self] in
                guard let self else { return }
                self.isConnected = connected
                self.connectionStatus = status
                self.gamepadService.setUsbConnected(connected)
                self.updateIdleTimer()
                if connected {
                    self.audioService.start(micMode: self.micMode, micMuted: self.micMuted)
                    // Send telemetryOnly on connect so iOS never clobbers Windows' persisted settings.json (fixes C5).
                    self.sendControlSync(telemetryOnly: true)
                } else {
                    self.audioService.stop()
                    self.gamepadService.stopRumble()
                    self.rumbleSummary = "Idle"
                }
            }
        }

        usbService.onMessageReceived = { [weak self] message in
            guard let self else { return }
            switch message {
            case .hello(let hello):
                if hello.sampleRate != ProtocolConstants.defaultSampleRate ||
                    hello.downChannels != ProtocolConstants.defaultDownChannels ||
                    hello.bitsPerSample != ProtocolConstants.defaultBitsPerSample {
                    Task { @MainActor [weak self] in
                        self?.statusHint = "Warning: PC audio format mismatch (\(hello.sampleRate) Hz / \(hello.downChannels) ch)."
                    }
                }

            case .audioDown(let pcm):
                self.audioService.enqueueDownlinkPcm(pcm)

            case .rumbleState(let rumble):
                self.gamepadService.applyRumble(rumble)
                Task { @MainActor [weak self] in
                    self?.rumbleSummary = (rumble.largeMotor == 0 && rumble.smallMotor == 0)
                        ? "Idle"
                        : "L:\(rumble.largeMotor) / R:\(rumble.smallMotor)"
                }

            case .controlSync(let sync):
                guard !sync.telemetryOnly else { return }
                Task { @MainActor [weak self] in
                    guard let self else { return }
                    // Direct @Published updates without .onChange feedback triggers (fixes C5).
                    self.micMode = sync.micMode
                    self.micMuted = sync.micMuted
                    self.gameGain = Double(sync.gameGain)
                    self.chatGain = Double(sync.chatGain)
                    self.masterGain = Double(sync.masterGain)
                    self.audioService.updatePolicy(micMode: sync.micMode, micMuted: sync.micMuted)
                }

            case .heartbeat, .audioUp, .gamepadState:
                break
            }
        }

        audioService.onMicFrameReady = { [weak self] pcmData in
            self?.usbService.send(.audioUp(pcmData))
        }

        audioService.onTelemetryChanged = { [weak self] update in
            Task { @MainActor [weak self] in
                guard let self else { return }
                self.routeName = update.routeName
                self.bluetoothProfile = update.bluetoothProfile
                self.sessionCategory = update.sessionCategory
                self.audioSharingLikely = update.audioSharingLikely
                self.statusHint = update.statusHint
                self.hfpMonoWarning = update.hfpMonoWarning
                if self.isConnected {
                    self.sendControlSync(telemetryOnly: true)
                }
            }
        }

        gamepadService.onControllerNameChanged = { [weak self] name in
            Task { @MainActor [weak self] in
                guard let self else { return }
                self.controllerName = name
                if self.isConnected {
                    self.sendControlSync(telemetryOnly: true)
                }
            }
        }

        gamepadService.onGamepadStateChanged = { [weak self] state in
            self?.usbService.send(.gamepadState(state))
        }
    }

    private func sendControlSync(telemetryOnly: Bool) {
        let payload = ControlSyncPayload(
            micMode: micMode,
            gameGain: UInt8(min(max(Int(round(gameGain)), 0), 100)),
            chatGain: UInt8(min(max(Int(round(chatGain)), 0), 100)),
            masterGain: UInt8(min(max(Int(round(masterGain)), 0), 100)),
            micMuted: micMuted,
            audioSharingLikelyActive: audioSharingLikely,
            sessionCategory: sessionCategory,
            bluetoothProfile: bluetoothProfile,
            routeName: routeName,
            controllerName: controllerName,
            telemetryOnly: telemetryOnly
        )
        usbService.send(.controlSync(payload))
    }

    private func updateIdleTimer() {
        UIApplication.shared.isIdleTimerDisabled = isConnected || isGamingMode
    }
}
