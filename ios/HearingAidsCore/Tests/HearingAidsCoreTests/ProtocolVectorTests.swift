import Foundation
import XCTest
@testable import HearingAidsCore

final class ProtocolVectorTests: XCTestCase {
    private struct VectorFile: Decodable {
        let version: Int
        let vectors: [VectorItem]
    }

    private struct VectorItem: Decodable {
        let name: String
        let type: UInt8
        let sequence: UInt32
        let frameHex: String
        let fields: [String: AnyCodable]
    }

    private struct AnyCodable: Decodable {
        let value: Any
        init(from decoder: Decoder) throws {
            let c = try decoder.singleValueContainer()
            if let b = try? c.decode(Bool.self) { value = b }
            else if let i = try? c.decode(Int64.self) { value = i }
            else if let s = try? c.decode(String.self) { value = s }
            else { throw DecodingError.dataCorruptedError(in: c, debugDescription: "Unsupported JSON type") }
        }
        var int64: Int64 { value as! Int64 }
        var bool: Bool { value as! Bool }
        var string: String { value as! String }
    }

    private func findVectorsURL() throws -> URL {
        var dir = URL(fileURLWithPath: #filePath).deletingLastPathComponent()
        for _ in 0..<8 {
            let candidate = dir.appendingPathComponent("shared/test-vectors/protocol-vectors.json")
            if FileManager.default.fileExists(atPath: candidate.path) {
                return candidate
            }
            dir = dir.deletingLastPathComponent()
        }
        throw NSError(domain: "ProtocolVectorTests", code: 1, userInfo: [NSLocalizedDescriptionKey: "protocol-vectors.json not found"])
    }

    private func hexToData(_ hex: String) -> Data {
        var data = Data(capacity: hex.count / 2)
        var idx = hex.startIndex
        while idx < hex.endIndex {
            let next = hex.index(idx, offsetBy: 2)
            let byte = UInt8(hex[idx..<next], radix: 16)!
            data.append(byte)
            idx = next
        }
        return data
    }

    func testGoldenVectorsBitForBitCrossPlatformParity() throws {
        let url = try findVectorsURL()
        let raw = try Data(contentsOf: url)
        let parsed = try JSONDecoder().decode(VectorFile.self, from: raw)

        XCTAssertEqual(parsed.version, Int(ProtocolConstants.version))
        XCTAssertGreaterThanOrEqual(parsed.vectors.count, 7)

        for v in parsed.vectors {
            let expected = hexToData(v.frameHex)
            let type = try XCTUnwrap(BridgeMessageType(rawValue: v.type))

            let msg: BridgeMessage
            switch type {
            case .hello:
                msg = .hello(HelloPayload(
                    sampleRate: UInt32(v.fields["sampleRate"]!.int64),
                    downChannels: UInt8(v.fields["downChannels"]!.int64),
                    upChannels: UInt8(v.fields["upChannels"]!.int64),
                    bitsPerSample: UInt8(v.fields["bitsPerSample"]!.int64),
                    downFrameMs: UInt8(v.fields["downFrameMs"]!.int64),
                    upFrameMs: UInt8(v.fields["upFrameMs"]!.int64),
                    role: EndpointRole(rawValue: UInt8(v.fields["role"]!.int64))!
                ))
            case .heartbeat:
                msg = .heartbeat(timestampMs: v.fields["timestampMs"]!.int64)
            case .audioDown:
                msg = .audioDown(hexToData(v.fields["pcmHex"]!.string))
            case .audioUp:
                msg = .audioUp(hexToData(v.fields["pcmHex"]!.string))
            case .gamepadState:
                msg = .gamepadState(GamepadStatePayload(
                    buttons: GamepadButtons(rawValue: UInt16(v.fields["buttons"]!.int64)),
                    leftTrigger: UInt8(v.fields["leftTrigger"]!.int64),
                    rightTrigger: UInt8(v.fields["rightTrigger"]!.int64),
                    leftThumbX: Int16(v.fields["leftThumbX"]!.int64),
                    leftThumbY: Int16(v.fields["leftThumbY"]!.int64),
                    rightThumbX: Int16(v.fields["rightThumbX"]!.int64),
                    rightThumbY: Int16(v.fields["rightThumbY"]!.int64)
                ))
            case .rumbleState:
                msg = .rumbleState(RumbleStatePayload(
                    largeMotor: UInt8(v.fields["largeMotor"]!.int64),
                    smallMotor: UInt8(v.fields["smallMotor"]!.int64),
                    durationMs: UInt16(v.fields["durationMs"]!.int64)
                ))
            case .controlSync:
                msg = .controlSync(ControlSyncPayload(
                    micMode: MicMode(rawValue: UInt8(v.fields["micMode"]!.int64))!,
                    gameGain: UInt8(v.fields["gameGain"]!.int64),
                    chatGain: UInt8(v.fields["chatGain"]!.int64),
                    masterGain: UInt8(v.fields["masterGain"]!.int64),
                    micMuted: v.fields["micMuted"]!.bool,
                    audioSharingLikelyActive: v.fields["audioSharingLikelyActive"]!.bool,
                    sessionCategory: AudioSessionCategoryState(rawValue: UInt8(v.fields["sessionCategory"]!.int64))!,
                    bluetoothProfile: BluetoothProfileState(rawValue: UInt8(v.fields["bluetoothProfile"]!.int64))!,
                    routeName: v.fields["routeName"]!.string,
                    controllerName: v.fields["controllerName"]!.string
                ))
            }

            let encoded = FrameCodec.encode(msg, sequence: v.sequence)
            XCTAssertEqual(encoded, expected, "Vector '\(v.name)' Swift encoding diverged from C# golden bytes")

            let decoder = FrameDecoder()
            decoder.append(expected)
            let decoded = try XCTUnwrap(decoder.nextFrame(), "Vector '\(v.name)' failed to decode")
            XCTAssertEqual(decoded.sequence, v.sequence)
            XCTAssertEqual(decoded.message, msg)
        }
    }

    func testOneByteFragmentationAndCorruptResync() {
        let garbage = Data([0xFF, 0x48, 0x41, 0x00, 0x48, 0x41, 0x49, 0x44, 0x01, 0x03, 0x50, 0xC3, 0x01, 0x00, 0x00, 0x00])
        let f1 = FrameCodec.encode(.rumbleState(RumbleStatePayload(largeMotor: 255, smallMotor: 80, durationMs: 120)), sequence: 10)
        let f2 = FrameCodec.encode(.controlSync(ControlSyncPayload(
            micMode: .off, gameGain: 90, chatGain: 50, masterGain: 100,
            micMuted: true, audioSharingLikelyActive: true,
            sessionCategory: .playback, bluetoothProfile: .audioSharing,
            routeName: String(repeating: "🎧", count: 40), controllerName: "Xbox 1708"
        )), sequence: 11)

        var combined = Data()
        combined.append(garbage)
        combined.append(f1)
        combined.append(f2)

        let decoder = FrameDecoder()
        var frames: [BridgeFrame] = []
        for byte in combined {
            decoder.append(Data([byte]))
            while let f = decoder.nextFrame() {
                frames.append(f)
            }
        }

        XCTAssertEqual(frames.count, 2)
        XCTAssertEqual(frames[0].sequence, 10)
        XCTAssertEqual(frames[1].sequence, 11)
        XCTAssertGreaterThan(decoder.droppedCorruptBytes, 0)
        if case .controlSync(let cs) = frames[1].message {
            XCTAssertLessThanOrEqual(cs.routeName.utf8.count, 128)
        } else {
            XCTFail("Expected controlSync")
        }
    }

    func testTelemetryOnlyFlagAndZeroLengthAudioRejection() throws {
        let emptyAudio = Data([0x48, 0x41, 0x49, 0x44, 0x01, 0x03, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00])
        let telemetryMsg = BridgeMessage.controlSync(ControlSyncPayload(
            micMode: .iPhoneMic, gameGain: 100, chatGain: 100, masterGain: 100,
            micMuted: false, audioSharingLikelyActive: true,
            sessionCategory: .playback, bluetoothProfile: .audioSharing,
            routeName: "AirPods Pro 2 + Beats Studio3", controllerName: "Xbox 1708",
            telemetryOnly: true
        ))
        let encoded = FrameCodec.encode(telemetryMsg, sequence: 77)

        var stream = Data()
        stream.append(emptyAudio)
        stream.append(encoded)

        let decoder = FrameDecoder()
        decoder.append(stream)
        let frame = try XCTUnwrap(decoder.nextFrame())
        XCTAssertEqual(frame.sequence, 77)
        XCTAssertGreaterThanOrEqual(decoder.droppedCorruptBytes, emptyAudio.count)
        if case .controlSync(let cs) = frame.message {
            XCTAssertTrue(cs.telemetryOnly)
            XCTAssertEqual(cs.routeName, "AirPods Pro 2 + Beats Studio3")
        } else {
            XCTFail("Expected controlSync")
        }
    }
}
