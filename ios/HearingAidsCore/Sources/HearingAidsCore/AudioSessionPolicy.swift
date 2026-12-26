import Foundation

public struct AudioSessionPlan: Equatable, Sendable {
    public let category: AudioSessionCategoryState
    public let allowBluetoothA2DP: Bool
    public let allowBluetoothHfp: Bool
    public let preferBuiltInMic: Bool
    public let shouldCaptureMic: Bool
    public let hfpMonoWarning: Bool
    public let audioSharingOptimal: Bool
    public let statusHint: String

    public init(
        category: AudioSessionCategoryState,
        allowBluetoothA2DP: Bool,
        allowBluetoothHfp: Bool,
        preferBuiltInMic: Bool,
        shouldCaptureMic: Bool,
        hfpMonoWarning: Bool,
        audioSharingOptimal: Bool,
        statusHint: String
    ) {
        self.category = category
        self.allowBluetoothA2DP = allowBluetoothA2DP
        self.allowBluetoothHfp = allowBluetoothHfp
        self.preferBuiltInMic = preferBuiltInMic
        self.shouldCaptureMic = shouldCaptureMic
        self.hfpMonoWarning = hfpMonoWarning
        self.audioSharingOptimal = audioSharingOptimal
        self.statusHint = statusHint
    }
}

public struct RouteClassification: Equatable, Sendable {
    public let routeName: String
    public let profile: BluetoothProfileState
    public let audioSharingLikely: Bool
}

/// Pure testable policy engine implementing Decision 1A:
/// - Mic Off OR Mic Muted -> pure `.playback` (full AirPods Pro 2 + Beats Studio 3 Audio Sharing & Spatial Audio)
/// - iPhone Mic (unmuted) -> `.playAndRecord` + `.allowBluetoothA2DP` (no HFP) + built-in mic
/// - Headphone Mic HFP (unmuted) -> `.playAndRecord` + `.allowBluetooth` (mono HFP warning)
public enum AudioSessionPolicy {
    public static func resolve(micMode: MicMode, micMuted: Bool) -> AudioSessionPlan {
        if micMode == .off || micMuted {
            return AudioSessionPlan(
                category: .playback,
                allowBluetoothA2DP: false,
                allowBluetoothHfp: false,
                preferBuiltInMic: false,
                shouldCaptureMic: false,
                hfpMonoWarning: false,
                audioSharingOptimal: true,
                statusHint: "Pure .playback mode — Audio Sharing & Spatial Audio fully unlocked."
            )
        }

        switch micMode {
        case .iPhoneMic:
            return AudioSessionPlan(
                category: .playAndRecord,
                allowBluetoothA2DP: true,
                allowBluetoothHfp: false,
                preferBuiltInMic: true,
                shouldCaptureMic: true,
                hfpMonoWarning: false,
                audioSharingOptimal: false,
                statusHint: "Stereo A2DP + iPhone 13 mic active. Tap Mute Mic or Off for simultaneous Audio Sharing."
            )

        case .headphoneHfp:
            return AudioSessionPlan(
                category: .playAndRecord,
                allowBluetoothA2DP: false,
                allowBluetoothHfp: true,
                preferBuiltInMic: false,
                shouldCaptureMic: true,
                hfpMonoWarning: true,
                audioSharingOptimal: false,
                statusHint: "Warning: Headphone Mic (HFP) downgrades Bluetooth audio to mono call quality."
            )

        case .off:
            return AudioSessionPlan(
                category: .playback,
                allowBluetoothA2DP: false,
                allowBluetoothHfp: false,
                preferBuiltInMic: false,
                shouldCaptureMic: false,
                hfpMonoWarning: false,
                audioSharingOptimal: true,
                statusHint: "Pure .playback mode — Audio Sharing & Spatial Audio fully unlocked."
            )
        }
    }

    public static func classifyRoute(outputPortTypes: [String], outputPortNames: [String]) -> RouteClassification {
        let a2dpCount = outputPortTypes.filter { $0 == "BluetoothA2DPOutput" }.count
        let hfpCount = outputPortTypes.filter { $0 == "BluetoothHFP" }.count
        let leCount = outputPortTypes.filter { $0 == "BluetoothLE" }.count
        let wiredCount = outputPortTypes.filter { $0 == "Headphones" || $0 == "LineOut" || $0 == "USBAudio" }.count
        let speakerCount = outputPortTypes.filter { $0 == "Speaker" || $0 == "Receiver" }.count

        let joinedNames = outputPortNames.filter { !$0.isEmpty }.joined(separator: " + ")
        let displayName = joinedNames.isEmpty ? "iPhone" : joinedNames

        if (a2dpCount + leCount) >= 2 {
            return RouteClassification(routeName: displayName, profile: .audioSharing, audioSharingLikely: true)
        }
        if hfpCount > 0 {
            return RouteClassification(routeName: displayName, profile: .hfp, audioSharingLikely: false)
        }
        if a2dpCount > 0 || leCount > 0 {
            return RouteClassification(routeName: displayName, profile: .a2dp, audioSharingLikely: false)
        }
        if wiredCount > 0 {
            return RouteClassification(routeName: displayName, profile: .wired, audioSharingLikely: false)
        }
        if speakerCount > 0 {
            return RouteClassification(routeName: displayName, profile: .builtInSpeaker, audioSharingLikely: false)
        }
        return RouteClassification(routeName: displayName, profile: .unknown, audioSharingLikely: false)
    }
}
