using HearingAids.Core.Protocol;

namespace HearingAids.Core.Audio;

/// <summary>
/// Zero-drop, allocation-free pull resampler converting 48 kHz mono 16-bit PCM from a PcmRingBuffer
/// into arbitrary WASAPI output sample rates (e.g., 44.1 kHz, 48 kHz, 96 kHz) and channel counts.
/// Pulls exact integer source samples required per output block so zero output frames are ever
/// discarded and phase stays continuous across arbitrary callback sizes.
/// </summary>
public sealed class StreamingMicResampler
{
    private readonly PcmRingBuffer _ring;
    private readonly int _targetSampleRate;
    private readonly int _targetChannels;
    private readonly double _step;

    private short[] _scratch = new short[1024];
    private float _prevSample;
    private float _currSample;
    private double _phase;
    private bool _primed;

    public StreamingMicResampler(PcmRingBuffer ring, int targetSampleRate, int targetChannels)
    {
        if (ring.Channels != 1)
            throw new ArgumentException("StreamingMicResampler requires a mono (1-channel) PcmRingBuffer.", nameof(ring));
        if (targetSampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(targetSampleRate));
        if (targetChannels <= 0) throw new ArgumentOutOfRangeException(nameof(targetChannels));

        _ring = ring;
        _targetSampleRate = targetSampleRate;
        _targetChannels = targetChannels;
        _step = (double)ProtocolConstants.DefaultSampleRate / targetSampleRate;
    }

    public void Reset()
    {
        _prevSample = 0f;
        _currSample = 0f;
        _phase = 0.0;
        _primed = false;
    }

    public void ReadInterleavedFloat(Span<float> destination)
    {
        if (destination.IsEmpty) return;
        if (destination.Length % _targetChannels != 0)
            throw new ArgumentException($"Destination length must be a multiple of {_targetChannels}.", nameof(destination));

        int outFrames = destination.Length / _targetChannels;

        // Fast exact path when virtual mic cable runs at native 48 kHz.
        if (_targetSampleRate == ProtocolConstants.DefaultSampleRate)
        {
            EnsureScratch(outFrames);
            var span = _scratch.AsSpan(0, outFrames);
            _ring.Read(span);
            for (int f = 0; f < outFrames; f++)
            {
                float sample = span[f] / 32768f;
                int baseIdx = f * _targetChannels;
                for (int ch = 0; ch < _targetChannels; ch++)
                    destination[baseIdx + ch] = sample;
            }
            _currSample = span[outFrames - 1] / 32768f;
            _prevSample = _currSample;
            _primed = true;
            return;
        }

        if (!_primed)
        {
            Span<short> first = stackalloc short[2];
            _ring.Read(first);
            _prevSample = first[0] / 32768f;
            _currSample = first[1] / 32768f;
            _phase = 0.0;
            _primed = true;
        }

        // Compute exact number of new source samples needed across all outFrames.
        double endPhase = _phase + _step * (outFrames - 1);
        int totalAdvances = (int)Math.Floor(endPhase);
        // Also advance once more after the final sample to leave _phase in [0, 1) for the next Read.
        double nextStartPhase = _phase + _step * outFrames;
        int nextAdvances = (int)Math.Floor(nextStartPhase);
        int samplesToPull = Math.Max(totalAdvances, nextAdvances);

        ReadOnlySpan<short> pulled = ReadOnlySpan<short>.Empty;
        if (samplesToPull > 0)
        {
            EnsureScratch(samplesToPull);
            var targetSpan = _scratch.AsSpan(0, samplesToPull);
            _ring.Read(targetSpan);
            pulled = targetSpan;
        }

        int pulledCursor = 0;
        for (int f = 0; f < outFrames; f++)
        {
            while (_phase >= 1.0 && pulledCursor < pulled.Length)
            {
                _prevSample = _currSample;
                _currSample = pulled[pulledCursor++] / 32768f;
                _phase -= 1.0;
            }

            float frac = (float)Math.Clamp(_phase, 0.0, 1.0);
            float sample = _prevSample + (_currSample - _prevSample) * frac;
            int baseIdx = f * _targetChannels;
            for (int ch = 0; ch < _targetChannels; ch++)
                destination[baseIdx + ch] = sample;

            _phase += _step;
        }

        while (_phase >= 1.0 && pulledCursor < pulled.Length)
        {
            _prevSample = _currSample;
            _currSample = pulled[pulledCursor++] / 32768f;
            _phase -= 1.0;
        }
    }

    private void EnsureScratch(int needed)
    {
        if (_scratch.Length < needed)
            _scratch = new short[Math.Max(needed, _scratch.Length * 2)];
    }
}
