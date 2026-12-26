using System.Buffers.Binary;
using HearingAids.Core.Protocol;

namespace HearingAids.Core.Audio;

public enum PcmEncoding
{
    IeeeFloat32,
    Pcm16,
    Pcm24,
    Pcm32
}

/// <summary>
/// Stateful streaming audio format converter:
/// - Decodes WASAPI Float32 / PCM16 / PCM24 / PCM32
/// - Downmixes mono, quad (4ch), and surround (5.1 / 7.1) to stereo
/// - Resamples continuously with exact cross-chunk linear interpolation to/from 48 kHz
/// </summary>
public sealed class AudioFormatConverter
{
    private double _downPhase;
    private float _downPrevL;
    private float _downPrevR;
    private bool _downHasPrev;

    private double _upPhase;
    private float _upPrevSample;
    private bool _upHasPrev;

    public void Reset()
    {
        _downPhase = 0;
        _downPrevL = 0;
        _downPrevR = 0;
        _downHasPrev = false;
        _upPhase = 0;
        _upPrevSample = 0;
        _upHasPrev = false;
    }

    public float[] ConvertToStereo48kFloat(
        ReadOnlySpan<byte> rawInput,
        int sourceSampleRate,
        int sourceChannels,
        PcmEncoding encoding)
    {
        if (sourceSampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sourceSampleRate));
        if (sourceChannels <= 0) throw new ArgumentOutOfRangeException(nameof(sourceChannels));
        if (rawInput.IsEmpty) return Array.Empty<float>();

        int bytesPerSample = encoding switch
        {
            PcmEncoding.Pcm16 => 2,
            PcmEncoding.Pcm24 => 3,
            PcmEncoding.Pcm32 or PcmEncoding.IeeeFloat32 => 4,
            _ => throw new ArgumentOutOfRangeException(nameof(encoding))
        };

        int frameBytes = bytesPerSample * sourceChannels;
        int srcFrames = rawInput.Length / frameBytes;
        if (srcFrames == 0) return Array.Empty<float>();

        var stereoSrc = new float[srcFrames * 2];
        for (int f = 0; f < srcFrames; f++)
        {
            int frameOffset = f * frameBytes;
            float l, r;
            if (sourceChannels == 1)
            {
                float mono = ReadSample(rawInput.Slice(frameOffset, bytesPerSample), encoding);
                l = mono;
                r = mono;
            }
            else if (sourceChannels == 2)
            {
                l = ReadSample(rawInput.Slice(frameOffset, bytesPerSample), encoding);
                r = ReadSample(rawInput.Slice(frameOffset + bytesPerSample, bytesPerSample), encoding);
            }
            else if (sourceChannels == 4)
            {
                // Quadraphonic layout: FL(0), FR(1), BL(2), BR(3)
                float fl = ReadSample(rawInput.Slice(frameOffset + 0 * bytesPerSample, bytesPerSample), encoding);
                float fr = ReadSample(rawInput.Slice(frameOffset + 1 * bytesPerSample, bytesPerSample), encoding);
                float bl = ReadSample(rawInput.Slice(frameOffset + 2 * bytesPerSample, bytesPerSample), encoding);
                float br = ReadSample(rawInput.Slice(frameOffset + 3 * bytesPerSample, bytesPerSample), encoding);
                const float norm = 0.7071f;
                l = (fl + 0.7071f * bl) * norm;
                r = (fr + 0.7071f * br) * norm;
            }
            else
            {
                // Standard Windows WAVEFORMATEXTENSIBLE 5.1 / 7.1 order: FL, FR, FC, LFE, BL, BR, (SL, SR)
                float fl = ReadSample(rawInput.Slice(frameOffset + 0 * bytesPerSample, bytesPerSample), encoding);
                float fr = ReadSample(rawInput.Slice(frameOffset + 1 * bytesPerSample, bytesPerSample), encoding);
                float fc = sourceChannels >= 3 ? ReadSample(rawInput.Slice(frameOffset + 2 * bytesPerSample, bytesPerSample), encoding) : 0f;
                float bl = sourceChannels >= 5 ? ReadSample(rawInput.Slice(frameOffset + 4 * bytesPerSample, bytesPerSample), encoding) : 0f;
                float br = sourceChannels >= 6 ? ReadSample(rawInput.Slice(frameOffset + 5 * bytesPerSample, bytesPerSample), encoding) : 0f;
                float sl = sourceChannels >= 7 ? ReadSample(rawInput.Slice(frameOffset + 6 * bytesPerSample, bytesPerSample), encoding) : 0f;
                float sr = sourceChannels >= 8 ? ReadSample(rawInput.Slice(frameOffset + 7 * bytesPerSample, bytesPerSample), encoding) : 0f;

                const float centerGain = 0.7071f;
                const float surroundGain = 0.5f;
                const float norm = 0.7f;
                l = (fl + centerGain * fc + surroundGain * (bl + sl)) * norm;
                r = (fr + centerGain * fc + surroundGain * (br + sr)) * norm;
            }

            stereoSrc[f * 2] = Sanitize(l);
            stereoSrc[f * 2 + 1] = Sanitize(r);
        }

        if (sourceSampleRate == ProtocolConstants.DefaultSampleRate)
        {
            _downPrevL = stereoSrc[(srcFrames - 1) * 2];
            _downPrevR = stereoSrc[(srcFrames - 1) * 2 + 1];
            _downHasPrev = true;
            return stereoSrc;
        }

        double step = (double)sourceSampleRate / ProtocolConstants.DefaultSampleRate;
        int estimatedOutFrames = (int)Math.Ceiling((srcFrames - _downPhase) / step) + 2;
        var output = new List<float>(Math.Max(estimatedOutFrames * 2, 2));

        // Stop at srcFrames - 1 so every emitted sample interpolates between two real endpoints;
        // carry fractional remainder (pos - srcFrames in [-1, step - 1)) into the next chunk
        // where idx0 == -1 cleanly interpolates between _downPrev and stereoSrc[0].
        double pos = _downPhase;
        double limit = srcFrames - 1;
        while (pos <= limit)
        {
            int idx0 = (int)Math.Floor(pos);
            float frac = (float)(pos - idx0);

            float l0, r0, l1, r1;
            if (idx0 < 0)
            {
                l0 = _downHasPrev ? _downPrevL : stereoSrc[0];
                r0 = _downHasPrev ? _downPrevR : stereoSrc[1];
                l1 = stereoSrc[0];
                r1 = stereoSrc[1];
            }
            else if (idx0 + 1 < srcFrames)
            {
                l0 = stereoSrc[idx0 * 2];
                r0 = stereoSrc[idx0 * 2 + 1];
                l1 = stereoSrc[(idx0 + 1) * 2];
                r1 = stereoSrc[(idx0 + 1) * 2 + 1];
            }
            else
            {
                l0 = stereoSrc[(srcFrames - 1) * 2];
                r0 = stereoSrc[(srcFrames - 1) * 2 + 1];
                l1 = l0;
                r1 = r0;
            }

            output.Add(l0 + (l1 - l0) * frac);
            output.Add(r0 + (r1 - r0) * frac);
            pos += step;
        }

        _downPhase = pos - srcFrames;
        _downPrevL = stereoSrc[(srcFrames - 1) * 2];
        _downPrevR = stereoSrc[(srcFrames - 1) * 2 + 1];
        _downHasPrev = true;
        return output.ToArray();
    }

    public float[] ConvertMono48kInt16ToInterleavedFloat(
        ReadOnlySpan<short> mono48kSamples,
        int targetSampleRate,
        int targetChannels)
    {
        if (targetSampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(targetSampleRate));
        if (targetChannels <= 0) throw new ArgumentOutOfRangeException(nameof(targetChannels));
        if (mono48kSamples.IsEmpty) return Array.Empty<float>();

        int srcFrames = mono48kSamples.Length;
        double step = (double)ProtocolConstants.DefaultSampleRate / targetSampleRate;
        int estimatedOutFrames = (int)Math.Ceiling((srcFrames - _upPhase) / step) + 2;
        var output = new List<float>(Math.Max(estimatedOutFrames * targetChannels, targetChannels));

        double pos = _upPhase;
        double limit = srcFrames - 1;
        while (pos <= limit)
        {
            int idx0 = (int)Math.Floor(pos);
            float frac = (float)(pos - idx0);

            float s0, s1;
            if (idx0 < 0)
            {
                s0 = _upHasPrev ? _upPrevSample : mono48kSamples[0] / 32768f;
                s1 = mono48kSamples[0] / 32768f;
            }
            else if (idx0 + 1 < srcFrames)
            {
                s0 = mono48kSamples[idx0] / 32768f;
                s1 = mono48kSamples[idx0 + 1] / 32768f;
            }
            else
            {
                s0 = mono48kSamples[srcFrames - 1] / 32768f;
                s1 = s0;
            }

            float sample = s0 + (s1 - s0) * frac;
            for (int ch = 0; ch < targetChannels; ch++)
                output.Add(sample);

            pos += step;
        }

        _upPhase = pos - srcFrames;
        _upPrevSample = mono48kSamples[srcFrames - 1] / 32768f;
        _upHasPrev = true;
        return output.ToArray();
    }

    private static float ReadSample(ReadOnlySpan<byte> bytes, PcmEncoding encoding) => encoding switch
    {
        PcmEncoding.IeeeFloat32 => BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(bytes)),
        PcmEncoding.Pcm16 => BinaryPrimitives.ReadInt16LittleEndian(bytes) / 32768f,
        PcmEncoding.Pcm24 => SignExtend24(bytes) / 8388608f,
        PcmEncoding.Pcm32 => BinaryPrimitives.ReadInt32LittleEndian(bytes) / 2147483648f,
        _ => 0f
    };

    private static int SignExtend24(ReadOnlySpan<byte> bytes)
    {
        int value = bytes[0] | (bytes[1] << 8) | (bytes[2] << 16);
        if ((value & 0x00800000) != 0)
            value |= unchecked((int)0xFF000000);
        return value;
    }

    private static float Sanitize(float v) => float.IsFinite(v) ? Math.Clamp(v, -4f, 4f) : 0f;
}
