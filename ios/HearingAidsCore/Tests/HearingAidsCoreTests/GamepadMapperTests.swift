import XCTest
@testable import HearingAidsCore

final class GamepadMapperTests: XCTestCase {
    func testAxisConversionHandlesExtremesAndNaN() {
        XCTAssertEqual(GamepadMapper.floatAxisToInt16(-1.5), Int16.min)
        XCTAssertEqual(GamepadMapper.floatAxisToInt16(-1.0), Int16.min)
        XCTAssertEqual(GamepadMapper.floatAxisToInt16(0.0), 0)
        XCTAssertEqual(GamepadMapper.floatAxisToInt16(1.0), Int16.max)
        XCTAssertEqual(GamepadMapper.floatAxisToInt16(1.5), Int16.max)
        XCTAssertEqual(GamepadMapper.floatAxisToInt16(.nan), 0)
    }

    func testMapsXboxModel1708ButtonsTriggersAndSticks() {
        var raw = RawGamepadSnapshot()
        raw.a = true
        raw.y = true
        raw.dpadUp = true
        raw.menu = true
        raw.leftTrigger = 1.0
        raw.rightTrigger = 0.5
        raw.leftThumbX = -1.0
        raw.leftThumbY = 1.0

        let mapped = GamepadMapper.map(raw)
        XCTAssertEqual(mapped.buttons, [.a, .y, .dpadUp, .start])
        XCTAssertEqual(mapped.leftTrigger, 255)
        XCTAssertEqual(mapped.rightTrigger, 128)
        XCTAssertEqual(mapped.leftThumbX, Int16.min)
        XCTAssertEqual(mapped.leftThumbY, Int16.max)
    }
}
