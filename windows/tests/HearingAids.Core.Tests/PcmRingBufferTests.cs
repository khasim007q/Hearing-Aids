using HearingAids.Core.Audio;
using Xunit;

namespace HearingAids.Core.Tests;

public sealed class PcmRingBufferTests
{
    [Fact]
    public void WrapAround_PreservesSampleOrderAcrossMultipleBufferCycles()
    {
        // Capacity 32 stereo frames (64 shorts); write/read 10 frames repeatedly across wrap boundary.
        var ring = new PcmRingBuffer(capacityFrames: 32, channels: 2, targetFrames: 16, lowWatermarkFrames: 4, highWatermarkFrames: 28);
        var writeBuf = new short[20]; // 10 stereo frames
        var readBuf = new short[20];

        short seq = 1;
        for (int cycle = 0; cycle < 12; cycle++)
        {
            for (int i = 0; i < writeBuf.Length; i++)
                writeBuf[i] = seq++;

            ring.Write(writeBuf);
            ring.Read(readBuf);

            Assert.Equal(writeBuf, readBuf);
        }
    }

    [Fact]
    public void Underrun_FadesLastSampleToZero_InsteadOfHardStepClick()
    {
        var ring = new PcmRingBuffer(capacityFrames: 64, channels: 2, targetFrames: 16, lowWatermarkFrames: 4, highWatermarkFrames: 48);

        // Write 2 frames at constant high amplitude (+20000), then ask for 10 frames to trigger underrun.
        short[] input = { 20000, -20000, 20000, -20000 };
        ring.Write(input);

        var output = new short[20]; // 10 stereo frames
        ring.Read(output);

        // First 2 frames exact
        Assert.Equal(20000, output[0]);
        Assert.Equal(-20000, output[1]);
        Assert.Equal(20000, output[2]);
        Assert.Equal(-20000, output[3]);

        // Frame 3 (first missing frame) must ramp smoothly downward rather than jumping instantly to 0
        Assert.InRange(output[4], 1, 19999);
        Assert.InRange(output[5], -19999, -1);
        // Final frame should reach near-zero silence
        Assert.True(Math.Abs(output[18]) < Math.Abs(output[4]));
        Assert.Equal(0, output[18]);
        Assert.Equal(0, output[19]);
        Assert.True(ring.UnderrunCount > 0);
    }

    [Fact]
    public void ClockDrift_AboveHighWatermark_DropsSingleFramePerReadToRecoverLatency()
    {
        var ring = new PcmRingBuffer(capacityFrames: 200, channels: 2, targetFrames: 40, lowWatermarkFrames: 20, highWatermarkFrames: 60);

        // Prefill 80 frames (above highWatermark 60)
        var prefill = new short[80 * 2];
        for (int i = 0; i < 80; i++)
        {
            prefill[i * 2] = (short)(i + 1);
            prefill[i * 2 + 1] = (short)(i + 1);
        }
        ring.Write(prefill);

        var outChunk = new short[20 * 2];
        ring.Read(outChunk);

        // Reading 20 frames when above high watermark should consume 21 frames (1 dropped gently)
        Assert.Equal(59, ring.BufferedFrames);
        Assert.Equal(1, ring.DriftDropCount);
    }

    [Fact]
    public void ClockDrift_BelowLowWatermark_DuplicatesOneFrameToSlowDrain()
    {
        var ring = new PcmRingBuffer(capacityFrames: 200, channels: 2, targetFrames: 60, lowWatermarkFrames: 30, highWatermarkFrames: 100);

        // Prefill 25 frames (below lowWatermark 30, but enough for a 20-frame read)
        var prefill = new short[25 * 2];
        for (int i = 0; i < 25; i++)
        {
            prefill[i * 2] = (short)(100 + i);
            prefill[i * 2 + 1] = (short)(200 + i);
        }
        ring.Write(prefill);

        var outChunk = new short[20 * 2];
        ring.Read(outChunk);

        // Consuming 19 real frames + 1 interpolated/repeated frame leaves 6 frames instead of 5
        Assert.Equal(6, ring.BufferedFrames);
        Assert.Equal(1, ring.DriftInsertCount);
    }

    [Fact]
    public void Overflow_KeepsMostRecentAudioAndClampsLatency()
    {
        var ring = new PcmRingBuffer(capacityFrames: 32, channels: 1, targetFrames: 16, lowWatermarkFrames: 8, highWatermarkFrames: 24);

        var huge = Enumerable.Range(1, 100).Select(x => (short)x).ToArray();
        ring.Write(huge);

        Assert.True(ring.BufferedFrames <= 32);
        Assert.True(ring.OverflowDropFrames > 0);

        var latest = new short[ring.BufferedFrames];
        ring.Read(latest);
        // Most recent sample (100) must be at the end
        Assert.Equal((short)100, latest[^1]);
    }

    [Fact]
    public void BugI10_LargeLatencySpike_FastRecoversTowardTargetInsteadOfDroppingOneFramePerCallback()
    {
        // Capacity 9600 (200ms), target 960 (20ms), low 480, high 1680 (35ms).
        // If a USB stall dumps 5000 frames (> 2 * highWatermark = 3360), fast-trim should snap latency near target.
        var ring = new PcmRingBuffer(capacityFrames: 9600, channels: 2, targetFrames: 960, lowWatermarkFrames: 480, highWatermarkFrames: 1680);
        ring.Write(new short[5000 * 2]);

        var outChunk = new short[512 * 2];
        ring.Read(outChunk);

        Assert.True(ring.BufferedFrames <= 1680, $"Expected fast recovery <= 1680 frames, got {ring.BufferedFrames}");
        Assert.True(ring.DriftDropCount > 100);
    }
}
