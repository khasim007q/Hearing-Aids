using HearingAids.Core.Audio;
using HearingAids.Core.Protocol;
using Xunit;

namespace HearingAids.Core.Tests;

public sealed class ChatMixEngineTests
{
    [Fact]
    public void Mix_FullVolumeGamePlusChat_SoftLimitsWithoutWrapAroundOrHardFlatTop()
    {
        var mixer = new ChatMixEngine();
        mixer.UpdateGains(gameGain: 100, chatGain: 100, masterGain: 100);

        // Feed two loud signals: 0.90 + 0.90 = 1.80, and 0.95 + 0.95 = 1.90
        var game = new float[ProtocolConstants.DownFrameSamplesPerChannel * 2];
        var chat = new float[ProtocolConstants.DownFrameSamplesPerChannel * 2];
        for (int i = 0; i < game.Length; i++)
        {
            game[i] = i < 200 ? 0.90f : 0.95f;
            chat[i] = i < 200 ? 0.90f : 0.95f;
        }

        mixer.PushMainStereo48k(game);
        mixer.PushChatStereo48k(chat);

        var output = new short[ProtocolConstants.DownFrameSamplesPerChannel * 2];
        mixer.MixNextFrame(output);

        // Must stay strictly positive (no int16 overflow wrap!) and monotonically preserve higher peak
        Assert.All(output, s => Assert.InRange(s, (short)28000, short.MaxValue));
        Assert.True(output[220] > output[10], "Soft limiter should preserve headroom ordering instead of hard flat-clipping both to 32767.");
    }

    [Fact]
    public void Mix_SilentChatLoopback_StillClocksOutMainAudioSteadily()
    {
        var mixer = new ChatMixEngine();
        mixer.UpdateGains(gameGain: 100, chatGain: 80, masterGain: 100);

        var game = Enumerable.Repeat(0.5f, ProtocolConstants.DownFrameSamplesPerChannel * 2).ToArray();
        mixer.PushMainStereo48k(game);
        // Deliberately push nothing to Chat (simulating silent Discord WASAPI loopback)

        var output = new short[ProtocolConstants.DownFrameSamplesPerChannel * 2];
        mixer.MixNextFrame(output);

        // 0.5 * 32767 ≈ 16383 (below soft-knee threshold 0.85, so exact linear!)
        Assert.InRange(output[0], (short)16300, (short)16450);

        // Next frame when Main goes silent fades smoothly over 7 frames (anti-click I9), then emits exact zeros
        mixer.MixNextFrame(output);
        Assert.InRange(output[0], (short)1, (short)16300);
        Assert.All(output.Skip(16), s => Assert.Equal((short)0, s));

        // Subsequent completely silent frame is 100% exact zeros
        mixer.MixNextFrame(output);
        Assert.All(output, s => Assert.Equal((short)0, s));
    }

    [Fact]
    public void FormatConverter_Downmixes51SurroundAndResamples44100To48000Hz()
    {
        // 44.1 kHz, 6-channel (5.1) float32 sine wave at 441 Hz for 100 ms (4410 frames)
        int srcRate = 44100;
        int srcChannels = 6;
        int srcFrames = 4410;
        var srcFloat = new float[srcFrames * srcChannels];
        for (int f = 0; f < srcFrames; f++)
        {
            float sample = MathF.Sin(2f * MathF.PI * 441f * f / srcRate) * 0.5f;
            srcFloat[f * 6 + 0] = sample; // FL
            srcFloat[f * 6 + 1] = sample; // FR
            srcFloat[f * 6 + 2] = sample; // Center
            srcFloat[f * 6 + 3] = 0f;     // LFE
            srcFloat[f * 6 + 4] = 0f;     // BL
            srcFloat[f * 6 + 5] = 0f;     // BR
        }

        byte[] rawBytes = new byte[srcFloat.Length * sizeof(float)];
        Buffer.BlockCopy(srcFloat, 0, rawBytes, 0, rawBytes.Length);

        var converter = new AudioFormatConverter();
        float[] stereo48k = converter.ConvertToStereo48kFloat(rawBytes, srcRate, srcChannels, PcmEncoding.IeeeFloat32);

        // Expected frame count ≈ 4800 frames (±2 frames for linear endpoint rounding)
        int outFrames = stereo48k.Length / 2;
        Assert.InRange(outFrames, 4796, 4804);
        Assert.All(stereo48k, s => Assert.False(float.IsNaN(s) || float.IsInfinity(s)));

        // Peak amplitude should remain bounded and non-zero
        float peak = stereo48k.Max(MathF.Abs);
        Assert.InRange(peak, 0.4f, 1.0f);
    }

    [Fact]
    public void FormatConverter_Resamples48kMonoInt16ToArbitraryRenderRateAndChannels()
    {
        // Incoming 48 kHz mono 16-bit (10 ms = 480 samples) -> 44.1 kHz stereo float32 (Virtual Mic render)
        var mono48k = new short[480];
        for (int i = 0; i < mono48k.Length; i++)
            mono48k[i] = (short)(MathF.Sin(2f * MathF.PI * 1000f * i / 48000f) * 16000f);

        var converter = new AudioFormatConverter();
        float[] stereo44k = converter.ConvertMono48kInt16ToInterleavedFloat(mono48k, targetSampleRate: 44100, targetChannels: 2);

        int outFrames = stereo44k.Length / 2;
        Assert.InRange(outFrames, 439, 443);
        // L and R channels should mirror the mono voice equally
        for (int f = 0; f < outFrames; f++)
            Assert.Equal(stereo44k[f * 2], stereo44k[f * 2 + 1]);
    }

    [Fact]
    public void BugC4_StreamingMicResampler_48kTo44100_PreservesAllFramesWithZeroDropOrDrift()
    {
        // Reproduces C4: RingBufferWaveProvider previously dropped 1 output frame per 440-frame pull at 44.1 kHz.
        var ring = new PcmRingBuffer(capacityFrames: 48000, channels: 1, targetFrames: 960, lowWatermarkFrames: 480, highWatermarkFrames: 48000);
        // Write 1.0 second of 48 kHz mono 440 Hz sine wave
        var sine48k = new short[48000];
        for (int i = 0; i < sine48k.Length; i++)
            sine48k[i] = (short)(MathF.Sin(2f * MathF.PI * 440f * i / 48000f) * 20000f);
        ring.Write(sine48k);

        var resampler = new StreamingMicResampler(ring, targetSampleRate: 44100, targetChannels: 2);
        var pulled = new List<float>(44100 * 2);
        var chunk = new float[440 * 2]; // exact failing block size from C4 audit

        // Pull 90 blocks = 39,600 stereo frames (~0.898 s of 44.1 kHz audio -> should consume ~43,102 src samples)
        for (int b = 0; b < 90; b++)
        {
            resampler.ReadInterleavedFloat(chunk);
            pulled.AddRange(chunk);
        }

        // Source consumed must closely match 39600 * (48000 / 44100) = 43102 (±8 frames), NOT drifted by +90 frames!
        int consumed = 48000 - ring.BufferedFrames;
        Assert.InRange(consumed, 43090, 43115);

        // Verify continuous waveform with zero step clicks at 440-frame block boundaries.
        // Max adjacent sample delta for 440 Hz @ 44.1 kHz amp ~0.61 is ~2*pi*440/44100 * 0.61 ≈ 0.038.
        float maxDelta = 0f;
        for (int f = 1; f < pulled.Count / 2; f++)
        {
            float d = MathF.Abs(pulled[f * 2] - pulled[(f - 1) * 2]);
            if (d > maxDelta) maxDelta = d;
        }
        Assert.True(maxDelta < 0.08f, $"Detected resampling click/discontinuity: maxDelta={maxDelta:F4}");
    }

    [Fact]
    public void BugI8_FormatConverter_CrossChunk44100To48000_HasNoBoundaryStepBuzz()
    {
        // Reproduces I8: splitting 44.1 kHz sine into small chunks must interpolate smoothly across chunk edges.
        const int srcRate = 44100;
        const int totalSrcFrames = 4410;
        var converter = new AudioFormatConverter();
        var allOut = new List<float>(9600);

        for (int start = 0; start < totalSrcFrames; start += 100)
        {
            int count = Math.Min(100, totalSrcFrames - start);
            var floats = new float[count * 2];
            for (int i = 0; i < count; i++)
            {
                float s = MathF.Sin(2f * MathF.PI * 500f * (start + i) / srcRate) * 0.6f;
                floats[i * 2] = s;
                floats[i * 2 + 1] = s;
            }
            byte[] bytes = new byte[floats.Length * sizeof(float)];
            Buffer.BlockCopy(floats, 0, bytes, 0, bytes.Length);
            allOut.AddRange(converter.ConvertToStereo48kFloat(bytes, srcRate, 2, PcmEncoding.IeeeFloat32));
        }

        // Max expected delta for 500 Hz @ 48 kHz amp 0.6 is 2*pi*500/48000*0.6 ≈ 0.039.
        float maxDelta = 0f;
        for (int f = 1; f < allOut.Count / 2; f++)
        {
            float d = MathF.Abs(allOut[f * 2] - allOut[(f - 1) * 2]);
            if (d > maxDelta) maxDelta = d;
        }
        Assert.True(maxDelta < 0.06f, $"Cross-chunk resampling discontinuity detected: maxDelta={maxDelta:F4}");
    }

    [Fact]
    public void BugM7_FormatConverter_Quad4Channel_RoutesBackLeftAndBackRightProperly()
    {
        // Quad layout: FL(0), FR(1), BL(2), BR(3). Put signal only on BL(2) and BR(3).
        float[] quad = { 0f, 0f, 0.8f, -0.6f, 0f, 0f, 0.8f, -0.6f };
        byte[] bytes = new byte[quad.Length * sizeof(float)];
        Buffer.BlockCopy(quad, 0, bytes, 0, bytes.Length);

        var converter = new AudioFormatConverter();
        float[] stereo = converter.ConvertToStereo48kFloat(bytes, 48000, 4, PcmEncoding.IeeeFloat32);

        Assert.True(stereo[0] > 0.2f, "Left output should include Back-Left (ch 2).");
        Assert.True(stereo[1] < -0.15f, "Right output should include Back-Right (ch 3), not drop it.");
    }

    [Fact]
    public void BugI9_ChatMixEngine_PartialUnderrun_FadesSmoothlyInsteadOfHardZeroClick()
    {
        var mixer = new ChatMixEngine();
        mixer.UpdateGains(100, 0, 100);

        // Push only 50 stereo frames (less than 240-frame output) at +0.6
        var partial = Enumerable.Repeat(0.6f, 50 * 2).ToArray();
        mixer.PushMainStereo48k(partial);

        var output = new short[ProtocolConstants.DownFrameSamplesPerChannel * 2];
        mixer.MixNextFrame(output);

        // Frame 49 is last real sample (~19660); frame 50 must fade smoothly rather than hard-dropping to 0
        Assert.InRange(output[49 * 2], (short)19500, (short)19700);
        Assert.InRange(output[50 * 2], (short)1000, (short)19000);
        Assert.Equal((short)0, output[70 * 2]);
    }
}
