import XCTest
@testable import HearingAidsCore

final class RingBufferTests: XCTestCase {
    func testWrapAroundPreservesExactSamples() {
        let ring = PcmRingBuffer(capacityFrames: 32, channels: 2, targetFrames: 16, lowWatermarkFrames: 4, highWatermarkFrames: 28)
        var seq: Int16 = 1
        var readBuf = [Int16](repeating: 0, count: 20)

        for _ in 0..<12 {
            var writeBuf = [Int16](repeating: 0, count: 20)
            for i in 0..<writeBuf.count {
                writeBuf[i] = seq
                seq &+= 1
            }
            ring.write(interleavedSamples: writeBuf)
            ring.read(into: &readBuf)
            XCTAssertEqual(readBuf, writeBuf)
        }
    }

    func testUnderrunFadesSmoothlyToZero() {
        let ring = PcmRingBuffer(capacityFrames: 64, channels: 2, targetFrames: 16, lowWatermarkFrames: 4, highWatermarkFrames: 48)
        ring.write(interleavedSamples: [20000, -20000, 20000, -20000])

        var out = [Int16](repeating: 0, count: 20)
        ring.read(into: &out)

        XCTAssertEqual(out[0], 20000)
        XCTAssertEqual(out[1], -20000)
        XCTAssertGreaterThan(out[4], 0)
        XCTAssertLessThan(out[4], 20000)
        XCTAssertEqual(out[18], 0)
        XCTAssertEqual(out[19], 0)
        XCTAssertGreaterThan(ring.underrunCount, 0)
    }

    func testDriftCompensationDropsAboveHighAndInsertsBelowLow() {
        let ring = PcmRingBuffer(capacityFrames: 200, channels: 2, targetFrames: 40, lowWatermarkFrames: 25, highWatermarkFrames: 60)
        ring.write(interleavedSamples: [Int16](repeating: 1000, count: 80 * 2))

        var chunk = [Int16](repeating: 0, count: 20 * 2)
        ring.read(into: &chunk)
        XCTAssertEqual(ring.bufferedFrames, 59)
        XCTAssertEqual(ring.driftDropCount, 1)

        // Drain below low watermark (25) to 23 frames, then read 20 frames -> insert 1 frame leaving 4
        ring.clear()
        ring.write(interleavedSamples: [Int16](repeating: 500, count: 23 * 2))
        ring.read(into: &chunk)
        XCTAssertEqual(ring.bufferedFrames, 4)
        XCTAssertEqual(ring.driftInsertCount, 1)
    }

    func testRealtimeDirectFloatReadAndFastStallRecovery() {
        let ring = PcmRingBuffer(capacityFrames: 9600, channels: 2, targetFrames: 960, lowWatermarkFrames: 480, highWatermarkFrames: 1680)
        // Write 5000 stereo frames via raw Data ingest (simulating USB stall burst > 2x highWatermark)
        var rawBytes = Data(capacity: 5000 * 4)
        for i in 0..<5000 {
            var l = Int16(16384).littleEndian
            var r = Int16(-16384).littleEndian
            withUnsafeBytes(of: &l) { rawBytes.append(contentsOf: $0) }
            withUnsafeBytes(of: &r) { rawBytes.append(contentsOf: $0) }
            _ = i
        }
        ring.write(pcmData: rawBytes)

        var left = [Float](repeating: 0, count: 512)
        var right = [Float](repeating: 0, count: 512)
        let ok = left.withUnsafeMutableBufferPointer { lBuf in
            right.withUnsafeMutableBufferPointer { rBuf in
                ring.readRealtimeFloat(left: lBuf.baseAddress!, right: rBuf.baseAddress!, frameCount: 512)
            }
        }

        XCTAssertTrue(ok)
        XCTAssertEqual(left[0], 0.5, accuracy: 0.001)
        XCTAssertEqual(right[0], -0.5, accuracy: 0.001)
        XCTAssertLessThanOrEqual(ring.bufferedFrames, 1680)
        XCTAssertGreaterThan(ring.driftDropCount, 100)
    }
}
