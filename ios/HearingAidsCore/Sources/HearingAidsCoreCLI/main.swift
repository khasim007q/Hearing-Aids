import Foundation
import HearingAidsCore

func hexString(_ data: Data) -> String {
    data.map { String(format: "%02x", $0) }.joined()
}

func emitJSON(_ dict: [String: Any]) {
    if let data = try? JSONSerialization.data(withJSONObject: dict, options: []),
       let str = String(data: data, encoding: .utf8) {
        print(str)
    }
}

let args = CommandLine.arguments
let mode = args.count > 1 ? args[1] : "help"

switch mode {
case "decode-stream":
    // Reads arbitrary raw/corrupted/fragmented HAID byte stream from stdin, decodes via Swift FrameDecoder,
    // re-encodes via Swift FrameCodec, and prints structured JSON for Python cross-language interop evals.
    let input = FileHandle.standardInput.readDataToEndOfFile()
    let decoder = FrameDecoder()
    var frames: [[String: Any]] = []

    // Feed 1 byte at a time to stress streaming boundary parsing.
    for byte in input {
        decoder.append(Data([byte]))
        while let f = decoder.nextFrame() {
            let reencoded = FrameCodec.encode(f.message, sequence: f.sequence)
            frames.append([
                "sequence": f.sequence,
                "type": f.message.messageType.rawValue,
                "reencodedHex": hexString(reencoded)
            ])
        }
    }

    emitJSON([
        "droppedCorruptBytes": decoder.droppedCorruptBytes,
        "frameCount": frames.count,
        "frames": frames
    ])

case "eval-policy":
    let off = AudioSessionPolicy.resolve(micMode: .off, micMuted: false)
    let mutedIphone = AudioSessionPolicy.resolve(micMode: .iPhoneMic, micMuted: true)
    let activeIphone = AudioSessionPolicy.resolve(micMode: .iPhoneMic, micMuted: false)
    let activeHfp = AudioSessionPolicy.resolve(micMode: .headphoneHfp, micMuted: false)
    let sharedRoute = AudioSessionPolicy.classifyRoute(
        outputPortTypes: ["BluetoothA2DPOutput", "BluetoothA2DPOutput"],
        outputPortNames: ["AirPods Pro 2", "Beats Studio3"]
    )
    emitJSON([
        "offCategory": off.category.rawValue,
        "mutedIphoneCategory": mutedIphone.category.rawValue,
        "activeIphoneA2DP": activeIphone.allowBluetoothA2DP,
        "activeIphoneHfp": activeIphone.allowBluetoothHfp,
        "activeIphoneBuiltInMic": activeIphone.preferBuiltInMic,
        "activeHfpWarning": activeHfp.hfpMonoWarning,
        "sharedRouteProfile": sharedRoute.profile.rawValue,
        "sharedRouteLikely": sharedRoute.audioSharingLikely
    ])

case "bench":
    let iterations = args.count > 2 ? (Int(args[2]) ?? 2000) : 2000

    func measure(_ n: Int, _ body: (Int) -> Void) -> [String: Any] {
        for i in 0..<min(200, n) { body(i) }
        var samplesUs = [Double](repeating: 0, count: n)
        let totalStart = DispatchTime.now().uptimeNanoseconds
        for i in 0..<n {
            let t0 = DispatchTime.now().uptimeNanoseconds
            body(i)
            let t1 = DispatchTime.now().uptimeNanoseconds
            samplesUs[i] = Double(t1 &- t0) / 1000.0
        }
        let totalSec = Double(DispatchTime.now().uptimeNanoseconds &- totalStart) / 1_000_000_000.0
        samplesUs.sort()
        let p50 = samplesUs[Int(Double(n) * 0.50)]
        let p95 = samplesUs[min(n - 1, Int(Double(n) * 0.95))]
        let p99 = samplesUs[min(n - 1, Int(Double(n) * 0.99))]
        let mean = samplesUs.reduce(0, +) / Double(n)
        return [
            "opsPerSec": round((Double(n) / max(totalSec, 1e-9)) * 10) / 10,
            "meanUs": round(mean * 1000) / 1000,
            "p50Us": round(p50 * 1000) / 1000,
            "p95Us": round(p95 * 1000) / 1000,
            "p99Us": round(p99 * 1000) / 1000
        ]
    }

    // 1. Swift zero-alloc CoreAudio RT readRealtimeFloat (512 stereo frames)
    let ring = PcmRingBuffer(capacityFrames: 9600, channels: 2, targetFrames: 960, lowWatermarkFrames: 480, highWatermarkFrames: 1920)
    let chunkData = Data(repeating: 0x20, count: 512 * 4)
    var left = [Float](repeating: 0, count: 512)
    var right = [Float](repeating: 0, count: 512)
    let rtRingStats = measure(iterations) { _ in
        ring.write(pcmData: chunkData)
        left.withUnsafeMutableBufferPointer { lBuf in
            right.withUnsafeMutableBufferPointer { rBuf in
                ring.readRealtimeFloat(left: lBuf.baseAddress!, right: rBuf.baseAddress!, frameCount: 512)
            }
        }
    }

    // 2. Swift FrameCodec + FrameDecoder (960B AudioDown)
    let pcm = Data(repeating: 0x42, count: ProtocolConstants.downFrameBytes)
    let decoder = FrameDecoder()
    let codecStats = measure(iterations) { i in
        let pkt = FrameCodec.encode(.audioDown(pcm), sequence: UInt32(i &+ 1))
        decoder.append(pkt)
        _ = decoder.nextFrame()
    }

    emitJSON([
        "platform": "ios-swift-core",
        "iterations": iterations,
        "benchmarks": [
            "swift_rt_ring_buffer_512f": rtRingStats,
            "swift_protocol_codec_audio_down": codecStats
        ]
    ])

default:
    fputs("Usage: HearingAidsCoreCLI <decode-stream|eval-policy|bench [N]>\n", stderr)
    exit(2)
}
