import CoreHaptics
import Foundation
import GameController
import HearingAidsCore

/// Discovers paired Xbox Wireless Controllers (e.g. Model 1708), streams GCController
/// button/stick/trigger updates via GamepadMapper, and drives dual grip rumble motors
/// through CoreHaptics (leftHandle + rightHandle, with .default locality fallback).
/// All mutable state and event emissions are strictly serialized on `queue` (fixes I2, I3, I4).
final class GamepadService {
    private let queue = DispatchQueue(label: "com.hearingaids.gamepad", qos: .userInteractive)
    private var activeController: GCController?
    private var leftHapticEngine: CHHapticEngine?
    private var rightHapticEngine: CHHapticEngine?
    private var fallbackHapticEngine: CHHapticEngine?
    private var leftPlayer: CHHapticAdvancedPatternPlayer?
    private var rightPlayer: CHHapticAdvancedPatternPlayer?
    private var fallbackPlayer: CHHapticAdvancedPatternPlayer?
    private var keepaliveTimer: DispatchSourceTimer?
    private var lastSentState = GamepadStatePayload.neutral
    private var isUsbConnected = false
    private var observersInstalled = false

    var onControllerNameChanged: ((String) -> Void)?
    var onGamepadStateChanged: ((GamepadStatePayload) -> Void)?

    func start() {
        queue.async { [weak self] in
            guard let self, !self.observersInstalled else { return }
            self.observersInstalled = true

            NotificationCenter.default.addObserver(
                self,
                selector: #selector(self.handleControllerConnected(_:)),
                name: .GCControllerDidConnect,
                object: nil
            )
            NotificationCenter.default.addObserver(
                self,
                selector: #selector(self.handleControllerDisconnected(_:)),
                name: .GCControllerDidDisconnect,
                object: nil
            )

            if let existing = GCController.controllers().first {
                self.attachLocked(controller: existing)
            } else {
                self.onControllerNameChanged?("")
            }
        }
    }

    func setUsbConnected(_ connected: Bool) {
        queue.async { [weak self] in
            guard let self else { return }
            self.isUsbConnected = connected
            if connected {
                if self.activeController != nil {
                    self.startKeepaliveTimerLocked()
                }
            } else {
                self.keepaliveTimer?.cancel()
                self.keepaliveTimer = nil
                self.applyRumbleLocked(.off)
            }
        }
    }

    func stop() {
        queue.async { [weak self] in
            guard let self else { return }
            self.isUsbConnected = false
            self.applyRumbleLocked(.off)
            self.keepaliveTimer?.cancel()
            self.keepaliveTimer = nil
        }
    }

    func applyRumble(_ rumble: RumbleStatePayload) {
        queue.async { [weak self] in
            self?.applyRumbleLocked(rumble)
        }
    }

    func stopRumble() {
        applyRumble(.off)
    }

    @objc private func handleControllerConnected(_ notification: Notification) {
        guard let controller = notification.object as? GCController else { return }
        queue.async { [weak self] in
            self?.attachLocked(controller: controller)
        }
    }

    @objc private func handleControllerDisconnected(_ notification: Notification) {
        guard let controller = notification.object as? GCController else { return }
        queue.async { [weak self] in
            guard let self else { return }
            if self.activeController === controller {
                self.detachActiveControllerLocked()
                if let fallback = GCController.controllers().first(where: { $0 !== controller }) {
                    self.attachLocked(controller: fallback)
                }
            }
        }
    }

    private func attachLocked(controller: GCController) {
        detachActiveControllerLocked()
        activeController = controller
        let name = controller.vendorName ?? "Xbox Controller"
        onControllerNameChanged?(name)

        if let gp = controller.extendedGamepad {
            gp.buttonHome?.preferredSystemGestureState = .disabled
            gp.valueChangedHandler = { [weak self, weak controller] gamepad, _ in
                let raw = GamepadService.snapshot(from: gamepad)
                self?.queue.async { [weak self, weak controller] in
                    guard let self, let controller, self.activeController === controller else { return }
                    let mapped = GamepadMapper.map(raw)
                    self.lastSentState = mapped
                    if self.isUsbConnected {
                        self.onGamepadStateChanged?(mapped)
                    }
                }
            }

            let initial = GamepadMapper.map(GamepadService.snapshot(from: gp))
            lastSentState = initial
            if isUsbConnected {
                onGamepadStateChanged?(initial)
            }
        }

        setupHapticsLocked(for: controller)
        if isUsbConnected {
            startKeepaliveTimerLocked()
        }
    }

    private func detachActiveControllerLocked() {
        activeController?.extendedGamepad?.valueChangedHandler = nil
        activeController = nil
        applyRumbleLocked(.off)
        teardownHapticsLocked()
        keepaliveTimer?.cancel()
        keepaliveTimer = nil
        lastSentState = .neutral
        if isUsbConnected {
            onGamepadStateChanged?(.neutral)
        }
        onControllerNameChanged?("")
    }

    private static func snapshot(from gp: GCExtendedGamepad) -> RawGamepadSnapshot {
        var raw = RawGamepadSnapshot()
        raw.a = gp.buttonA.isPressed
        raw.b = gp.buttonB.isPressed
        raw.x = gp.buttonX.isPressed
        raw.y = gp.buttonY.isPressed
        raw.dpadUp = gp.dpad.up.isPressed
        raw.dpadDown = gp.dpad.down.isPressed
        raw.dpadLeft = gp.dpad.left.isPressed
        raw.dpadRight = gp.dpad.right.isPressed
        raw.leftShoulder = gp.leftShoulder.isPressed
        raw.rightShoulder = gp.rightShoulder.isPressed
        raw.leftThumbstickButton = gp.leftThumbstickButton?.isPressed ?? false
        raw.rightThumbstickButton = gp.rightThumbstickButton?.isPressed ?? false
        raw.menu = gp.buttonMenu.isPressed
        raw.options = gp.buttonOptions?.isPressed ?? false
        raw.home = gp.buttonHome?.isPressed ?? false
        raw.leftTrigger = gp.leftTrigger.value
        raw.rightTrigger = gp.rightTrigger.value
        raw.leftThumbX = gp.leftThumbstick.xAxis.value
        raw.leftThumbY = gp.leftThumbstick.yAxis.value
        raw.rightThumbX = gp.rightThumbstick.xAxis.value
        raw.rightThumbY = gp.rightThumbstick.yAxis.value
        return raw
    }

    private func startKeepaliveTimerLocked() {
        keepaliveTimer?.cancel()
        let timer = DispatchSource.makeTimerSource(queue: queue)
        timer.schedule(deadline: .now() + 0.016, repeating: 0.016) // ~60 Hz while USB connected & active
        timer.setEventHandler { [weak self] in
            guard let self, self.isUsbConnected, self.activeController != nil else { return }
            if self.lastSentState != .neutral {
                self.onGamepadStateChanged?(self.lastSentState)
            }
        }
        timer.resume()
        keepaliveTimer = timer
    }

    private func setupHapticsLocked(for controller: GCController) {
        teardownHapticsLocked()
        guard let haptics = controller.haptics else { return }

        leftHapticEngine = createConfiguredEngine(haptics: haptics, locality: .leftHandle, clearPlayers: { [weak self] in
            self?.leftPlayer = nil
        })
        rightHapticEngine = createConfiguredEngine(haptics: haptics, locality: .rightHandle, clearPlayers: { [weak self] in
            self?.rightPlayer = nil
        })

        // Fallback to .default locality if controller firmware doesn't expose split handles (fixes I3).
        if leftHapticEngine == nil && rightHapticEngine == nil {
            fallbackHapticEngine = createConfiguredEngine(haptics: haptics, locality: .default, clearPlayers: { [weak self] in
                self?.fallbackPlayer = nil
            })
        }
    }

    private func createConfiguredEngine(
        haptics: GCDeviceHaptics,
        locality: GCHapticsLocality,
        clearPlayers: @escaping () -> Void
    ) -> CHHapticEngine? {
        guard let engine = haptics.createEngine(withLocality: locality) else { return nil }
        engine.playsHapticsOnly = true
        engine.resetHandler = { [weak self, weak engine] in
            self?.queue.async {
                clearPlayers()
                try? engine?.start()
            }
        }
        engine.stoppedHandler = { [weak self] _ in
            self?.queue.async {
                clearPlayers()
            }
        }
        try? engine.start()
        return engine
    }

    private func teardownHapticsLocked() {
        try? leftPlayer?.stop(atTime: CHHapticTimeImmediate)
        try? rightPlayer?.stop(atTime: CHHapticTimeImmediate)
        try? fallbackPlayer?.stop(atTime: CHHapticTimeImmediate)
        leftPlayer = nil
        rightPlayer = nil
        fallbackPlayer = nil
        leftHapticEngine?.stop(completionHandler: nil)
        rightHapticEngine?.stop(completionHandler: nil)
        fallbackHapticEngine?.stop(completionHandler: nil)
        leftHapticEngine = nil
        rightHapticEngine = nil
        fallbackHapticEngine = nil
    }

    private func applyRumbleLocked(_ rumble: RumbleStatePayload) {
        let continuous = (rumble.durationMs == 0)
        let duration: TimeInterval = continuous ? 1.0 : TimeInterval(rumble.durationMs) / 1000.0

        if leftHapticEngine != nil || rightHapticEngine != nil {
            driveMotor(
                engine: leftHapticEngine,
                player: &leftPlayer,
                intensity: Float(rumble.largeMotor) / 255.0,
                sharpness: 0.2,
                duration: duration,
                loopContinuous: continuous
            )
            driveMotor(
                engine: rightHapticEngine,
                player: &rightPlayer,
                intensity: Float(rumble.smallMotor) / 255.0,
                sharpness: 0.85,
                duration: duration,
                loopContinuous: continuous
            )
        } else if let fallback = fallbackHapticEngine {
            let combined = Float(max(rumble.largeMotor, rumble.smallMotor)) / 255.0
            let sharpness: Float = rumble.smallMotor > rumble.largeMotor ? 0.75 : 0.3
            driveMotor(
                engine: fallback,
                player: &fallbackPlayer,
                intensity: combined,
                sharpness: sharpness,
                duration: duration,
                loopContinuous: continuous
            )
        }
    }

    private func driveMotor(
        engine: CHHapticEngine?,
        player: inout CHHapticAdvancedPatternPlayer?,
        intensity: Float,
        sharpness: Float,
        duration: TimeInterval,
        loopContinuous: Bool
    ) {
        try? player?.stop(atTime: CHHapticTimeImmediate)
        player = nil

        guard let engine, intensity > 0.01 else { return }
        let intensityParam = CHHapticEventParameter(parameterID: .hapticIntensity, value: min(max(intensity, 0), 1))
        let sharpnessParam = CHHapticEventParameter(parameterID: .hapticSharpness, value: sharpness)
        let event = CHHapticEvent(
            eventType: .hapticContinuous,
            parameters: [intensityParam, sharpnessParam],
            relativeTime: 0,
            duration: duration
        )

        do {
            try engine.start()
            let pattern = try CHHapticPattern(events: [event], parameters: [])
            let newPlayer = try engine.makeAdvancedPlayer(with: pattern)
            if loopContinuous {
                // Continuous XInput vibration stays active until the next (0, 0) rumble packet (fixes I2).
                newPlayer.loopEnabled = true
                newPlayer.loopEnd = duration
            }
            try newPlayer.start(atTime: CHHapticTimeImmediate)
            player = newPlayer
        } catch {
            // Ignore transient haptics server resets; resetHandler will restart engine.
        }
    }
}
