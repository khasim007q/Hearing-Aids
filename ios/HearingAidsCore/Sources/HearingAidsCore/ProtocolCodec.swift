import Foundation

public enum ProtocolConstants {
    public static let magic: [UInt8] = [0x48, 0x41, 0x49, 0x44] // "HAID"
    public static let version: UInt8 = 1
    public static let headerSize = 12
    public static let maxPayloadBytes = 16384
    public static let maxStringUtf8Bytes = 128

    public static let defaultBridgeTcpPort: UInt16 = 49420
    public static let defaultSampleRate: UInt32 = 48000
    public static let defaultDownChannels: UInt8 = 2
    public static let defaultUpChannels: UInt8 = 1
    public static let defaultBitsPerSample: UInt8 = 16
    public static let defaultDownFrameMs: UInt8 = 5
    public static let defaultUpFrameMs: UInt8 = 10

    public static let downFrameSamplesPerChannel = 240
    public static let downFrameBytes = 960
    public static let upFrameSamples = 480
    public static let upFrameBytes = 960

    public static let heartbeatIntervalSec: TimeInterval = 0.5
    public static let heartbeatTimeoutSec: TimeInterval = 1.5
}

public enum BridgeMessageType: UInt8, Sendable {
    case hello = 1
    case heartbeat = 2
    case audioDown = 3
    case audioUp = 4
    case gamepadState = 5
    case rumbleState = 6
    case controlSync = 7
}

public enum EndpointRole: UInt8, Sendable {
    case windowsHost = 1
    case iosClient = 2
}

public enum MicMode: UInt8, CaseIterable, Identifiable, Sendable {
    case off = 0
    case iPhoneMic = 1
    case headphoneHfp = 2

    public var id: UInt8 { rawValue }

    public var displayName: String {
        switch self {
        case .off: return "Off (Audio Sharing Ready)"
        case .iPhoneMic: return "iPhone Mic (Stereo Audio)"
        case .headphoneHfp: return "Headphone Mic (HFP Mono)"
        }
    }
}

public enum AudioSessionCategoryState: UInt8, Sendable {
    case unknown = 0
    case playback = 1
    case playAndRecord = 2
}

public enum BluetoothProfileState: UInt8, Sendable {
    case unknown = 0
    case a2dp = 1
    case hfp = 2
    case audioSharing = 3
    case builtInSpeaker = 4
    case wired = 5

    public var displayName: String {
        switch self {
        case .unknown: return "Unknown"
        case .a2dp: return "A2DP Stereo"
        case .hfp: return "HFP Mono"
        case .audioSharing: return "Audio Sharing"
        case .builtInSpeaker: return "iPhone Speaker"
        case .wired: return "Wired"
        }
    }
}

public struct GamepadButtons: OptionSet, Hashable, Sendable {
    public let rawValue: UInt16
    public init(rawValue: UInt16) { self.rawValue = rawValue }

    public static let dpadUp        = GamepadButtons(rawValue: 1 << 0)
    public static let dpadDown      = GamepadButtons(rawValue: 1 << 1)
    public static let dpadLeft      = GamepadButtons(rawValue: 1 << 2)
    public static let dpadRight     = GamepadButtons(rawValue: 1 << 3)
    public static let start         = GamepadButtons(rawValue: 1 << 4)
    public static let back          = GamepadButtons(rawValue: 1 << 5)
    public static let leftThumb     = GamepadButtons(rawValue: 1 << 6)
    public static let rightThumb    = GamepadButtons(rawValue: 1 << 7)
    public static let leftShoulder  = GamepadButtons(rawValue: 1 << 8)
    public static let rightShoulder = GamepadButtons(rawValue: 1 << 9)
    public static let guide         = GamepadButtons(rawValue: 1 << 10)
    public static let a             = GamepadButtons(rawValue: 1 << 12)
    public static let b             = GamepadButtons(rawValue: 1 << 13)
    public static let x             = GamepadButtons(rawValue: 1 << 14)
    public static let y             = GamepadButtons(rawValue: 1 << 15)
}

public struct HelloPayload: Equatable, Sendable {
    public var sampleRate: UInt32
    public var downChannels: UInt8
    public var upChannels: UInt8
    public var bitsPerSample: UInt8
    public var downFrameMs: UInt8
    public var upFrameMs: UInt8
    public var role: EndpointRole

    public init(
        sampleRate: UInt32 = ProtocolConstants.defaultSampleRate,
        downChannels: UInt8 = ProtocolConstants.defaultDownChannels,
        upChannels: UInt8 = ProtocolConstants.defaultUpChannels,
        bitsPerSample: UInt8 = ProtocolConstants.defaultBitsPerSample,
        downFrameMs: UInt8 = ProtocolConstants.defaultDownFrameMs,
        upFrameMs: UInt8 = ProtocolConstants.defaultUpFrameMs,
        role: EndpointRole = .iosClient
    ) {
        self.sampleRate = sampleRate
        self.downChannels = downChannels
        self.upChannels = upChannels
        self.bitsPerSample = bitsPerSample
        self.downFrameMs = downFrameMs
        self.upFrameMs = upFrameMs
        self.role = role
    }
}

public struct GamepadStatePayload: Equatable, Sendable {
    public var buttons: GamepadButtons
    public var leftTrigger: UInt8
    public var rightTrigger: UInt8
    public var leftThumbX: Int16
    public var leftThumbY: Int16
    public var rightThumbX: Int16
    public var rightThumbY: Int16

    public static let neutral = GamepadStatePayload(
        buttons: [],
        leftTrigger: 0,
        rightTrigger: 0,
        leftThumbX: 0,
        leftThumbY: 0,
        rightThumbX: 0,
        rightThumbY: 0
    )

    public init(
        buttons: GamepadButtons,
        leftTrigger: UInt8,
        rightTrigger: UInt8,
        leftThumbX: Int16,
        leftThumbY: Int16,
        rightThumbX: Int16,
        rightThumbY: Int16
    ) {
        self.buttons = buttons
        self.leftTrigger = leftTrigger
        self.rightTrigger = rightTrigger
        self.leftThumbX = leftThumbX
        self.leftThumbY = leftThumbY
        self.rightThumbX = rightThumbX
        self.rightThumbY = rightThumbY
    }
}

public struct RumbleStatePayload: Equatable, Sendable {
    public var largeMotor: UInt8
    public var smallMotor: UInt8
    public var durationMs: UInt16

    public static let off = RumbleStatePayload(largeMotor: 0, smallMotor: 0, durationMs: 0)

    public init(largeMotor: UInt8, smallMotor: UInt8, durationMs: UInt16) {
        self.largeMotor = largeMotor
        self.smallMotor = smallMotor
        self.durationMs = durationMs
    }
}

public struct ControlSyncPayload: Equatable, Sendable {
    public var micMode: MicMode
    public var gameGain: UInt8
    public var chatGain: UInt8
    public var masterGain: UInt8
    public var micMuted: Bool
    public var audioSharingLikelyActive: Bool
    public var sessionCategory: AudioSessionCategoryState
    public var bluetoothProfile: BluetoothProfileState
    public var routeName: String
    public var controllerName: String
    public var telemetryOnly: Bool

    public init(
        micMode: MicMode,
        gameGain: UInt8,
        chatGain: UInt8,
        masterGain: UInt8,
        micMuted: Bool,
        audioSharingLikelyActive: Bool,
        sessionCategory: AudioSessionCategoryState,
        bluetoothProfile: BluetoothProfileState,
        routeName: String,
        controllerName: String,
        telemetryOnly: Bool = false
    ) {
        self.micMode = micMode
        self.gameGain = min(gameGain, 100)
        self.chatGain = min(chatGain, 100)
        self.masterGain = min(masterGain, 100)
        self.micMuted = micMuted
        self.audioSharingLikelyActive = audioSharingLikelyActive
        self.sessionCategory = sessionCategory
        self.bluetoothProfile = bluetoothProfile
        self.routeName = routeName
        self.controllerName = controllerName
        self.telemetryOnly = telemetryOnly
    }
}

public enum BridgeMessage: Equatable, Sendable {
    case hello(HelloPayload)
    case heartbeat(timestampMs: Int64)
    case audioDown(Data)
    case audioUp(Data)
    case gamepadState(GamepadStatePayload)
    case rumbleState(RumbleStatePayload)
    case controlSync(ControlSyncPayload)

    public var messageType: BridgeMessageType {
        switch self {
        case .hello: return .hello
        case .heartbeat: return .heartbeat
        case .audioDown: return .audioDown
        case .audioUp: return .audioUp
        case .gamepadState: return .gamepadState
        case .rumbleState: return .rumbleState
        case .controlSync: return .controlSync
        }
    }
}

public struct BridgeFrame: Equatable, Sendable {
    public let sequence: UInt32
    public let message: BridgeMessage

    public init(sequence: UInt32, message: BridgeMessage) {
        self.sequence = sequence
        self.message = message
    }
}

public enum FrameCodec {
    public static func encode(_ message: BridgeMessage, sequence: UInt32) -> Data {
        let payload = encodePayload(message)
        precondition(payload.count <= ProtocolConstants.maxPayloadBytes, "Payload exceeds max size")

        var data = Data(capacity: ProtocolConstants.headerSize + payload.count)
        data.append(contentsOf: ProtocolConstants.magic)
        data.append(ProtocolConstants.version)
        data.append(message.messageType.rawValue)
        appendLE(&data, UInt16(payload.count))
        appendLE(&data, sequence)
        data.append(payload)
        return data
    }

    private static func encodePayload(_ message: BridgeMessage) -> Data {
        switch message {
        case .hello(let h):
            var d = Data(capacity: 12)
            appendLE(&d, h.sampleRate)
            d.append(h.downChannels)
            d.append(h.upChannels)
            d.append(h.bitsPerSample)
            d.append(h.downFrameMs)
            d.append(h.upFrameMs)
            d.append(h.role.rawValue)
            appendLE(&d, UInt16(0))
            return d

        case .heartbeat(let ts):
            var d = Data(capacity: 8)
            appendLE(&d, ts)
            return d

        case .audioDown(let pcm):
            precondition(!pcm.isEmpty && pcm.count % 4 == 0, "AudioDown PCM must be positive multiple of 4 bytes")
            return pcm

        case .audioUp(let pcm):
            precondition(!pcm.isEmpty && pcm.count % 2 == 0, "AudioUp PCM must be positive multiple of 2 bytes")
            return pcm

        case .gamepadState(let gp):
            var d = Data(capacity: 12)
            appendLE(&d, gp.buttons.rawValue)
            d.append(gp.leftTrigger)
            d.append(gp.rightTrigger)
            appendLE(&d, gp.leftThumbX)
            appendLE(&d, gp.leftThumbY)
            appendLE(&d, gp.rightThumbX)
            appendLE(&d, gp.rightThumbY)
            return d

        case .rumbleState(let rb):
            var d = Data(capacity: 4)
            d.append(rb.largeMotor)
            d.append(rb.smallMotor)
            appendLE(&d, rb.durationMs)
            return d

        case .controlSync(let cs):
            let routeBytes = truncateUtf8Safe(cs.routeName, maxBytes: ProtocolConstants.maxStringUtf8Bytes)
            let ctrlBytes = truncateUtf8Safe(cs.controllerName, maxBytes: ProtocolConstants.maxStringUtf8Bytes)
            var d = Data(capacity: 9 + routeBytes.count + ctrlBytes.count)
            d.append(cs.micMode.rawValue)
            d.append(min(cs.gameGain, 100))
            d.append(min(cs.chatGain, 100))
            d.append(min(cs.masterGain, 100))
            var flags: UInt8 = 0
            if cs.micMuted { flags |= 0x01 }
            if cs.audioSharingLikelyActive { flags |= 0x02 }
            if cs.telemetryOnly { flags |= 0x04 }
            d.append(flags)
            d.append(cs.sessionCategory.rawValue)
            d.append(cs.bluetoothProfile.rawValue)
            d.append(UInt8(routeBytes.count))
            d.append(UInt8(ctrlBytes.count))
            d.append(routeBytes)
            d.append(ctrlBytes)
            return d
        }
    }

    internal static func decodePayload(type: BridgeMessageType, payload: Data) -> BridgeMessage? {
        let b = [UInt8](payload)
        switch type {
        case .hello:
            guard b.count == 12, let role = EndpointRole(rawValue: b[9]) else { return nil }
            return .hello(HelloPayload(
                sampleRate: readUInt32LE(b, 0),
                downChannels: b[4],
                upChannels: b[5],
                bitsPerSample: b[6],
                downFrameMs: b[7],
                upFrameMs: b[8],
                role: role
            ))

        case .heartbeat:
            guard b.count == 8 else { return nil }
            return .heartbeat(timestampMs: readInt64LE(b, 0))

        case .audioDown:
            guard !b.isEmpty, b.count % 4 == 0 else { return nil }
            return .audioDown(payload)

        case .audioUp:
            guard !b.isEmpty, b.count % 2 == 0 else { return nil }
            return .audioUp(payload)

        case .gamepadState:
            guard b.count == 12 else { return nil }
            return .gamepadState(GamepadStatePayload(
                buttons: GamepadButtons(rawValue: readUInt16LE(b, 0)),
                leftTrigger: b[2],
                rightTrigger: b[3],
                leftThumbX: readInt16LE(b, 4),
                leftThumbY: readInt16LE(b, 6),
                rightThumbX: readInt16LE(b, 8),
                rightThumbY: readInt16LE(b, 10)
            ))

        case .rumbleState:
            guard b.count == 4 else { return nil }
            return .rumbleState(RumbleStatePayload(
                largeMotor: b[0],
                smallMotor: b[1],
                durationMs: readUInt16LE(b, 2)
            ))

        case .controlSync:
            guard b.count >= 9,
                  let micMode = MicMode(rawValue: b[0]),
                  let category = AudioSessionCategoryState(rawValue: b[5]),
                  let profile = BluetoothProfileState(rawValue: b[6])
            else { return nil }

            let routeLen = Int(b[7])
            let ctrlLen = Int(b[8])
            guard routeLen <= ProtocolConstants.maxStringUtf8Bytes,
                  ctrlLen <= ProtocolConstants.maxStringUtf8Bytes,
                  b.count == 9 + routeLen + ctrlLen
            else { return nil }

            let routeData = Data(b[9..<(9 + routeLen)])
            let ctrlData = Data(b[(9 + routeLen)..<(9 + routeLen + ctrlLen)])
            guard let routeStr = String(data: routeData, encoding: .utf8),
                  let ctrlStr = String(data: ctrlData, encoding: .utf8)
            else { return nil }

            return .controlSync(ControlSyncPayload(
                micMode: micMode,
                gameGain: min(b[1], 100),
                chatGain: min(b[2], 100),
                masterGain: min(b[3], 100),
                micMuted: (b[4] & 0x01) != 0,
                audioSharingLikelyActive: (b[4] & 0x02) != 0,
                sessionCategory: category,
                bluetoothProfile: profile,
                routeName: routeStr,
                controllerName: ctrlStr,
                telemetryOnly: (b[4] & 0x04) != 0
            ))
        }
    }

    private static func truncateUtf8Safe(_ text: String, maxBytes: Int) -> Data {
        let full = Data(text.utf8)
        if full.count <= maxBytes { return full }
        var out = Data()
        out.reserveCapacity(maxBytes)
        for scalar in text.unicodeScalars {
            let scalarUtf8 = Array(String(scalar).utf8)
            if out.count + scalarUtf8.count > maxBytes { break }
            out.append(contentsOf: scalarUtf8)
        }
        return out
    }

    private static func appendLE<T: FixedWidthInteger>(_ data: inout Data, _ value: T) {
        var le = value.littleEndian
        withUnsafeBytes(of: &le) { data.append(contentsOf: $0) }
    }

    private static func readUInt16LE(_ b: [UInt8], _ o: Int) -> UInt16 {
        UInt16(b[o]) | (UInt16(b[o + 1]) << 8)
    }

    private static func readInt16LE(_ b: [UInt8], _ o: Int) -> Int16 {
        Int16(bitPattern: readUInt16LE(b, o))
    }

    private static func readUInt32LE(_ b: [UInt8], _ o: Int) -> UInt32 {
        UInt32(b[o])
            | (UInt32(b[o + 1]) << 8)
            | (UInt32(b[o + 2]) << 16)
            | (UInt32(b[o + 3]) << 24)
    }

    private static func readInt64LE(_ b: [UInt8], _ o: Int) -> Int64 {
        var acc: UInt64 = 0
        for i in 0..<8 {
            acc |= UInt64(b[o + i]) << UInt64(i * 8)
        }
        return Int64(bitPattern: acc)
    }
}

public final class FrameDecoder {
    private var buffer: [UInt8] = []
    private var readOffset = 0
    public private(set) var droppedCorruptBytes: Int = 0

    public init() {
        buffer.reserveCapacity(8192)
    }

    public func append(_ data: Data) {
        guard !data.isEmpty else { return }
        if readOffset > 0 && (readOffset >= 4096 || readOffset >= buffer.count / 2) {
            buffer.removeFirst(readOffset)
            readOffset = 0
        }
        buffer.append(contentsOf: data)
    }

    public func reset() {
        buffer.removeAll(keepingCapacity: true)
        readOffset = 0
    }

    public func nextFrame() -> BridgeFrame? {
        while true {
            let avail = buffer.count - readOffset
            guard avail >= 4 else { return nil }

            guard let magicRel = findMagicIndex(startingAt: readOffset) else {
                let drop = max(0, avail - 3)
                readOffset += drop
                droppedCorruptBytes += drop
                compactIfEmpty()
                return nil
            }

            if magicRel > 0 {
                readOffset += magicRel
                droppedCorruptBytes += magicRel
            }

            let rem = buffer.count - readOffset
            guard rem >= ProtocolConstants.headerSize else { return nil }

            let version = buffer[readOffset + 4]
            let rawType = buffer[readOffset + 5]
            let payloadLen = Int(UInt16(buffer[readOffset + 6]) | (UInt16(buffer[readOffset + 7]) << 8))
            let seq = UInt32(buffer[readOffset + 8])
                | (UInt32(buffer[readOffset + 9]) << 8)
                | (UInt32(buffer[readOffset + 10]) << 16)
                | (UInt32(buffer[readOffset + 11]) << 24)

            guard let msgType = BridgeMessageType(rawValue: rawType),
                  isHeaderPlausible(version: version, type: msgType, payloadLength: payloadLen)
            else {
                readOffset += 1
                droppedCorruptBytes += 1
                continue
            }

            let totalLen = ProtocolConstants.headerSize + payloadLen
            guard rem >= totalLen else { return nil }

            let payloadStart = readOffset + ProtocolConstants.headerSize
            let payloadData = Data(buffer[payloadStart..<(payloadStart + payloadLen)])
            guard let msg = FrameCodec.decodePayload(type: msgType, payload: payloadData) else {
                readOffset += 1
                droppedCorruptBytes += 1
                continue
            }

            readOffset += totalLen
            compactIfEmpty()
            return BridgeFrame(sequence: seq, message: msg)
        }
    }

    private func findMagicIndex(startingAt start: Int) -> Int? {
        let count = buffer.count
        guard count - start >= 4 else { return nil }
        let m = ProtocolConstants.magic
        for i in start...(count - 4) {
            if buffer[i] == m[0] && buffer[i + 1] == m[1] && buffer[i + 2] == m[2] && buffer[i + 3] == m[3] {
                return i - start
            }
        }
        return nil
    }

    private func isHeaderPlausible(version: UInt8, type: BridgeMessageType, payloadLength: Int) -> Bool {
        guard version == ProtocolConstants.version,
              payloadLength <= ProtocolConstants.maxPayloadBytes else { return false }

        switch type {
        case .hello: return payloadLength == 12
        case .heartbeat: return payloadLength == 8
        case .audioDown: return payloadLength > 0 && payloadLength % 4 == 0
        case .audioUp: return payloadLength > 0 && payloadLength % 2 == 0
        case .gamepadState: return payloadLength == 12
        case .rumbleState: return payloadLength == 4
        case .controlSync: return payloadLength >= 9 && payloadLength <= 9 + (ProtocolConstants.maxStringUtf8Bytes * 2)
        }
    }

    private func compactIfEmpty() {
        if readOffset >= buffer.count {
            buffer.removeAll(keepingCapacity: true)
            readOffset = 0
        }
    }
}
