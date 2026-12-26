import Foundation

public struct RawGamepadSnapshot: Sendable {
    public var a: Bool = false
    public var b: Bool = false
    public var x: Bool = false
    public var y: Bool = false
    public var dpadUp: Bool = false
    public var dpadDown: Bool = false
    public var dpadLeft: Bool = false
    public var dpadRight: Bool = false
    public var leftShoulder: Bool = false
    public var rightShoulder: Bool = false
    public var leftThumbstickButton: Bool = false
    public var rightThumbstickButton: Bool = false
    public var menu: Bool = false
    public var options: Bool = false
    public var home: Bool = false
    public var leftTrigger: Float = 0
    public var rightTrigger: Float = 0
    public var leftThumbX: Float = 0
    public var leftThumbY: Float = 0
    public var rightThumbX: Float = 0
    public var rightThumbY: Float = 0

    public init() {}
}

public enum GamepadMapper {
    public static func floatAxisToInt16(_ value: Float) -> Int16 {
        guard value.isFinite else { return 0 }
        let clamped = min(max(value, -1.0), 1.0)
        if clamped <= -1.0 { return Int16.min }
        if clamped >= 1.0 { return Int16.max }
        return clamped < 0
            ? Int16(roundf(clamped * 32768.0))
            : Int16(roundf(clamped * 32767.0))
    }

    public static func floatTriggerToUInt8(_ value: Float) -> UInt8 {
        guard value.isFinite else { return 0 }
        let clamped = min(max(value, 0.0), 1.0)
        return UInt8(roundf(clamped * 255.0))
    }

    public static func map(_ raw: RawGamepadSnapshot) -> GamepadStatePayload {
        var buttons: GamepadButtons = []
        if raw.dpadUp { buttons.insert(.dpadUp) }
        if raw.dpadDown { buttons.insert(.dpadDown) }
        if raw.dpadLeft { buttons.insert(.dpadLeft) }
        if raw.dpadRight { buttons.insert(.dpadRight) }
        if raw.menu { buttons.insert(.start) }
        if raw.options { buttons.insert(.back) }
        if raw.leftThumbstickButton { buttons.insert(.leftThumb) }
        if raw.rightThumbstickButton { buttons.insert(.rightThumb) }
        if raw.leftShoulder { buttons.insert(.leftShoulder) }
        if raw.rightShoulder { buttons.insert(.rightShoulder) }
        if raw.home { buttons.insert(.guide) }
        if raw.a { buttons.insert(.a) }
        if raw.b { buttons.insert(.b) }
        if raw.x { buttons.insert(.x) }
        if raw.y { buttons.insert(.y) }

        return GamepadStatePayload(
            buttons: buttons,
            leftTrigger: floatTriggerToUInt8(raw.leftTrigger),
            rightTrigger: floatTriggerToUInt8(raw.rightTrigger),
            leftThumbX: floatAxisToInt16(raw.leftThumbX),
            leftThumbY: floatAxisToInt16(raw.leftThumbY),
            rightThumbX: floatAxisToInt16(raw.rightThumbX),
            rightThumbY: floatAxisToInt16(raw.rightThumbY)
        )
    }
}
