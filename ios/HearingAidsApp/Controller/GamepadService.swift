import CoreHaptics
import Foundation
import GameController
import HearingAidsCore

/// Discovers paired Xbox Wireless Controllers (e.g. Model 1708), streams GCController
/// button/stick/trigger updates via GamepadMapper, and drives dual grip rumble motors
/// through CoreHaptics (leftHandle + rightHandle).
final class GamepadService {
    private var activeController: GCController?
    private var leftHapticEngine: CHHapticEngine?
    private var rightHapticEngine: CHHapticEngine?
    private var leftPlayer: CHHapticAdvancedPatternPlayer?
    private var rightPlayer: CHHapticAdvancedPatternPlayer?
    private var keepaliveTimer: DispatchSourceTimer?
    private let queue = DispatchQueue(label: "com.hearingaids.gamepad", qos: .userInteractive)
    private var lastSentState = GamepadStatePayload.neutral
    private var observersInstalled = false

    var onControllerNameChanged: ((String) -> Void)?
    var onGamepadStateChanged: ((GamepadStatePayload) -> Void)?

    func start() {
        guard !observersInstalled else { return }
        observersInstalled = true

        NotificationCenter.default.addObserver(
            self,
            selector: #selector(handleControllerConnected(_:)),
            name: .GCControllerDidConnect,
            object: nil
        )
        NotificationCenter.default.addObserver(
            self,
            selector: #selector(handleControllerDisconnected(_:)),
            name: .GCControllerDidDisconnect,
            object: nil
        )

        if let existing = GCController.controllers().first {
            attach(controller: existing)
        } else {
            onControllerNameChanged?("")
        }
    }

    func stop() {
        stopRumble()
        keepaliveTimer?.cancel()
        keepaliveTimer = nil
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
        attach(controller: controller)
    }

    @objc private func handleControllerDisconnected(_ notification: Notification) {
        guard let controller = notification.object as? GCController else { return }
        if activeController === controller {
            detachActiveController()
            if let fallback = GCController.controllers().first(where: { $0 !== controller }) {
                attach(controller: fallback)
            }
        }
    }

    private func attach(controller: GCController) {
        detachActiveController()
        activeController = controller
        let name = controller.vendorName ?? "Xbox Controller"
        onControllerNameChanged?(name)

        if let gp = controller.extendedGamepad {
            gp.valueChangedHandler = { [weak self] gamepad, _ in
                self?.emitSnapshot(from: gamepad)
            }
            emitSnapshot(from: gp)
        }

        setupHaptics(for: controller)
        startKeepaliveTimer()
    }

    private func detachActiveController() {
        activeController?.extendedGamepad?.valueChangedHandler = nil
        activeController = nil
        stopRumble()
        teardownHaptics()
        keepaliveTimer?.cancel()
        keepaliveTimer = nil
        lastSentState = .neutral
        onGamepadStateChanged?(.neutral)
        onControllerNameChanged?("")
    }

    private func emitSnapshot(from gp: GCExtendedGamepad) {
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

        let mapped = GamepadMapper.map(raw)
        queue.async { [weak self] in
            guard let self else { return }
            self.lastSentState = mapped
            self.onGamepadStateChanged?(mapped)
        }
    }

    private func startKeepaliveTimer() {
        keepaliveTimer?.cancel()
        let timer = DispatchSource.makeTimerSource(queue: queue)
        timer.schedule(deadline: .now() + 0.016, repeating: 0.016) // ~60 Hz while non-neutral
        timer.setEventHandler { [weak self] in
            guard let self, self.activeController != nil else { return }
            if self.lastSentState != .neutral {
                self.onGamepadStateChanged?(self.lastSentState)
            }
        }
        timer.resume()
        keepaliveTimer = timer
    }

    private func setupHaptics(for controller: GCController) {
        teardownHaptics()
        guard let haptics = controller.haptics else { return }

        if let leftEngine = haptics.createEngine(withLocality: .leftHandle) {
            try? leftEngine.start()
            leftHapticEngine = leftEngine
        }
        if let rightEngine = haptics.createEngine(withLocality: .rightHandle) {
            try? rightEngine.start()
            rightHapticEngine = rightEngine
        }
    }

    private func teardownHaptics() {
        try? leftPlayer?.stop(atTime: CHHapticTimeImmediate)
        try? rightPlayer?.stop(atTime: CHHapticTimeImmediate)
        leftPlayer = nil
        rightPlayer = nil
        leftHapticEngine?.stop(completionHandler: nil)
        rightHapticEngine?.stop(completionHandler: nil)
        leftHapticEngine = nil
        rightHapticEngine = nil
    }

    private func applyRumbleLocked(_ rumble: RumbleStatePayload) {
        let duration: TimeInterval = rumble.durationMs > 0 ? TimeInterval(rumble.durationMs) / 1000.0 : 1.5
        driveMotor(
            engine: leftHapticEngine,
            player: &leftPlayer,
            intensity: Float(rumble.largeMotor) / 255.0,
            sharpness: 0.2,
            duration: duration
        )
        driveMotor(
            engine: rightHapticEngine,
            player: &rightPlayer,
            intensity: Float(rumble.smallMotor) / 255.0,
            sharpness: 0.85,
            duration: duration
        )
    }

    private func driveMotor(
        engine: CHHapticEngine?,
        player: inout CHHapticAdvancedPatternPlayer?,
        intensity: Float,
        sharpness: Float,
        duration: TimeInterval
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
            try newPlayer.start(atTime: CHHapticTimeImmediate)
            player = newPlayer
        } catch {
            // Ignore transient haptics engine resets when app backgrounds/foregrounds.
        }
    }
}
