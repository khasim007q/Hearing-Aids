import XCTest
@testable import HearingAidsCore

final class AudioSessionPolicyTests: XCTestCase {
    func testDecision1A_MicOffOrMutedAlwaysSwitchesToPurePlayback() {
        let offPlan = AudioSessionPolicy.resolve(micMode: .off, micMuted: false)
        XCTAssertEqual(offPlan.category, .playback)
        XCTAssertFalse(offPlan.shouldCaptureMic)
        XCTAssertTrue(offPlan.audioSharingOptimal)

        let mutedIphonePlan = AudioSessionPolicy.resolve(micMode: .iPhoneMic, micMuted: true)
        XCTAssertEqual(mutedIphonePlan.category, .playback)
        XCTAssertFalse(mutedIphonePlan.shouldCaptureMic)
        XCTAssertTrue(mutedIphonePlan.audioSharingOptimal)

        let mutedHfpPlan = AudioSessionPolicy.resolve(micMode: .headphoneHfp, micMuted: true)
        XCTAssertEqual(mutedHfpPlan.category, .playback)
        XCTAssertFalse(mutedHfpPlan.hfpMonoWarning)
    }

    func testDecision1A_UnmutedIphoneMicLocksA2dpWithoutHfp() {
        let plan = AudioSessionPolicy.resolve(micMode: .iPhoneMic, micMuted: false)
        XCTAssertEqual(plan.category, .playAndRecord)
        XCTAssertTrue(plan.allowBluetoothA2DP)
        XCTAssertFalse(plan.allowBluetoothHfp)
        XCTAssertTrue(plan.preferBuiltInMic)
        XCTAssertTrue(plan.shouldCaptureMic)
        XCTAssertFalse(plan.hfpMonoWarning)
    }

    func testDecision1A_UnmutedHeadphoneMicWarnsHfpMono() {
        let plan = AudioSessionPolicy.resolve(micMode: .headphoneHfp, micMuted: false)
        XCTAssertEqual(plan.category, .playAndRecord)
        XCTAssertTrue(plan.allowBluetoothHfp)
        XCTAssertFalse(plan.preferBuiltInMic)
        XCTAssertTrue(plan.hfpMonoWarning)
    }

    func testRouteClassificationDetectsDualAppleAudioSharing() {
        let shared = AudioSessionPolicy.classifyRoute(
            outputPortTypes: ["BluetoothA2DPOutput", "BluetoothA2DPOutput"],
            outputPortNames: ["AirPods Pro 2", "Beats Studio3"]
        )
        XCTAssertEqual(shared.profile, .audioSharing)
        XCTAssertTrue(shared.audioSharingLikely)
        XCTAssertEqual(shared.routeName, "AirPods Pro 2 + Beats Studio3")

        let single = AudioSessionPolicy.classifyRoute(
            outputPortTypes: ["BluetoothA2DPOutput"],
            outputPortNames: ["AirPods Pro 2"]
        )
        XCTAssertEqual(single.profile, .a2dp)
        XCTAssertFalse(single.audioSharingLikely)
    }
}
