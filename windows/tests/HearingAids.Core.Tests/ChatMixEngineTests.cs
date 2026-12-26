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

        // Next frame when Main also goes silent must emit clean zeros (not stale garbage)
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
}
