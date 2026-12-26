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
    private var suppressRemoteSync = false

    init() {
        wireCallbacks()
    }

    func start() {
        audioService.start(micMode: micMode, micMuted: micMuted)
        gamepadService.start()
        usbService.start()
        updateIdleTimer()
    }

    func setMicMode(_ mode: MicMode) {
        guard micMode != mode else { return }
        micMode = mode
        audioService.updatePolicy(micMode: micMode, micMuted: micMuted)
        if !suppressRemoteSync { sendControlSync() }
    }

    func toggleMicMute() {
        micMuted.toggle()
        audioService.updatePolicy(micMode: micMode, micMuted: micMuted)
        if !suppressRemoteSync { sendControlSync() }
    }

    func onSliderChanged() {
        if !suppressRemoteSync { sendControlSync() }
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
                self.updateIdleTimer()
                if connected {
                    self.sendControlSync()
                } else {
                    self.gamepadService.stopRumble()
                    self.rumbleSummary = "Idle"
                }
            }
        }

        usbService.onMessageReceived = { [weak self] message in
            guard let self else { return }
            switch message {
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
                Task { @MainActor [weak self] in
                    guard let self else { return }
                    self.suppressRemoteSync = true
                    self.micMode = sync.micMode
                    self.micMuted = sync.micMuted
                    self.gameGain = Double(sync.gameGain)
                    self.chatGain = Double(sync.chatGain)
                    self.masterGain = Double(sync.masterGain)
                    self.suppressRemoteSync = false
                    self.audioService.updatePolicy(micMode: sync.micMode, micMuted: sync.micMuted)
                }

            case .hello, .heartbeat, .audioUp, .gamepadState:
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
                    self.sendControlSync()
                }
            }
        }

        gamepadService.onControllerNameChanged = { [weak self] name in
            Task { @MainActor [weak self] in
                guard let self else { return }
                self.controllerName = name
                if self.isConnected {
                    self.sendControlSync()
                }
            }
        }

        gamepadService.onGamepadStateChanged = { [weak self] state in
            self?.usbService.send(.gamepadState(state))
        }
    }

    private func sendControlSync() {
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
            controllerName: controllerName
        )
        usbService.send(.controlSync(payload))
    }

    private func updateIdleTimer() {
        UIApplication.shared.isIdleTimerDisabled = isConnected || isGamingMode
    }
}
