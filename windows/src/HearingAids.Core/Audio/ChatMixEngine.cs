using HearingAids.Core.Protocol;

namespace HearingAids.Core.Audio;

/// <summary>
/// Dual-channel (Main/Game + Chat/Discord) PC-side stereo 48 kHz mixer.
/// Runs on a steady 5 ms cadence (240 stereo frames) so silent WASAPI loopback
/// sources never stall the downstream USB stream, with an 8-frame underrun fade-out
/// and a C1-continuous soft-knee limiter above 0.75 to prevent harsh clipping.
/// </summary>
public sealed class ChatMixEngine
{
    private const int ChannelBufferCapacityFrames = 4800; // 100 ms max burst buffer per source
    private const int MaxLatencyFrames = 2400;            // 50 ms cap before trimming oldest samples

    private readonly FloatStereoQueue _mainQueue = new(ChannelBufferCapacityFrames, MaxLatencyFrames);
    private readonly FloatStereoQueue _chatQueue = new(ChannelBufferCapacityFrames, MaxLatencyFrames);

    private volatile float _gameGain = 1.0f;
    private volatile float _chatGain = 1.0f;
    private volatile float _masterGain = 1.0f;

    public int MainBufferedFrames => _mainQueue.BufferedFrames;
    public int ChatBufferedFrames => _chatQueue.BufferedFrames;

    public void UpdateGains(byte gameGain, byte chatGain, byte masterGain)
    {
        _gameGain = Math.Clamp(gameGain, (byte)0, (byte)100) / 100f;
        _chatGain = Math.Clamp(chatGain, (byte)0, (byte)100) / 100f;
        _masterGain = Math.Clamp(masterGain, (byte)0, (byte)100) / 100f;
    }

    public void Clear()
    {
        _mainQueue.Clear();
        _chatQueue.Clear();
    }

    public void PushMainStereo48k(ReadOnlySpan<float> interleavedStereo) => _mainQueue.Write(interleavedStereo);

    public void PushChatStereo48k(ReadOnlySpan<float> interleavedStereo) => _chatQueue.Write(interleavedStereo);

    public void MixNextFrame(Span<short> outputInterleavedStereo)
    {
        int expectedSamples = ProtocolConstants.DownFrameSamplesPerChannel * 2;
        if (outputInterleavedStereo.Length != expectedSamples)
            throw new ArgumentException($"Output buffer must be exactly {expectedSamples} samples (5 ms stereo 48 kHz).", nameof(outputInterleavedStereo));

        Span<float> mainScratch = stackalloc float[expectedSamples];
        Span<float> chatScratch = stackalloc float[expectedSamples];

        _mainQueue.ReadOrFadeZero(mainScratch);
        _chatQueue.ReadOrFadeZero(chatScratch);

        float gGame = _gameGain;
        float gChat = _chatGain;
        float gMaster = _masterGain;

        for (int i = 0; i < expectedSamples; i++)
        {
            float mixed = (mainScratch[i] * gGame + chatScratch[i] * gChat) * gMaster;
            float limited = SoftLimit(mixed);
            int scaled = (int)MathF.Round(limited * 32767f);
            outputInterleavedStereo[i] = (short)Math.Clamp(scaled, short.MinValue, short.MaxValue);
        }
    }

    /// <summary>
    /// Transparent linear gain up to 0.75, then C1-continuous algebraic soft-knee saturation
    /// (threshold + headroom * u / (1 + u)) so summed Game + Chat peaks up to 2.0 stay punchy
    /// and monotonic without flat-top clipping or int16 overflow.
    /// </summary>
    public static float SoftLimit(float x)
    {
        if (!float.IsFinite(x)) return 0f;
        const float threshold = 0.75f;
        const float headroom = 1.0f - threshold; // 0.25
        float abs = MathF.Abs(x);
        if (abs <= threshold)
            return x;

        float excess = (abs - threshold) / headroom;
        float shaped = threshold + headroom * (excess / (1.0f + excess));
        return MathF.CopySign(Math.Min(shaped, 1.0f), x);
    }

    private sealed class FloatStereoQueue
    {
        private readonly object _gate = new();
        private readonly float[] _buffer;
        private readonly int _capacityFrames;
        private readonly int _maxLatencyFrames;
        private int _readFrame;
        private int _writeFrame;
        private int _bufferedFrames;
        private float _lastL;
        private float _lastR;

        public FloatStereoQueue(int capacityFrames, int maxLatencyFrames)
        {
            _capacityFrames = capacityFrames;
            _maxLatencyFrames = maxLatencyFrames;
            _buffer = new float[capacityFrames * 2];
        }

        public int BufferedFrames
        {
            get { lock (_gate) return _bufferedFrames; }
        }

        public void Clear()
        {
            lock (_gate)
            {
                _readFrame = 0;
                _writeFrame = 0;
                _bufferedFrames = 0;
                _lastL = 0f;
                _lastR = 0f;
            }
        }

        public void Write(ReadOnlySpan<float> interleavedStereo)
        {
            int frames = interleavedStereo.Length / 2;
            if (frames == 0) return;

            lock (_gate)
            {
                if (frames >= _capacityFrames)
                {
                    int skip = frames - _maxLatencyFrames;
                    interleavedStereo = interleavedStereo.Slice(skip * 2);
                    frames = _maxLatencyFrames;
                    _readFrame = 0;
                    _writeFrame = 0;
                    _bufferedFrames = 0;
                }
                else if (_bufferedFrames + frames > _maxLatencyFrames)
                {
                    int trim = (_bufferedFrames + frames) - _maxLatencyFrames;
                    int drop = Math.Min(trim, _bufferedFrames);
                    _readFrame = (_readFrame + drop) % _capacityFrames;
                    _bufferedFrames -= drop;
                }

                int firstFrames = Math.Min(frames, _capacityFrames - _writeFrame);
                interleavedStereo.Slice(0, firstFrames * 2).CopyTo(_buffer.AsSpan(_writeFrame * 2, firstFrames * 2));
                int remFrames = frames - firstFrames;
                if (remFrames > 0)
                    interleavedStereo.Slice(firstFrames * 2, remFrames * 2).CopyTo(_buffer.AsSpan(0, remFrames * 2));

                _writeFrame = (_writeFrame + frames) % _capacityFrames;
                _bufferedFrames += frames;
            }
        }

        public void ReadOrFadeZero(Span<float> destInterleavedStereo)
        {
            int requestedFrames = destInterleavedStereo.Length / 2;
            lock (_gate)
            {
                int avail = Math.Min(requestedFrames, _bufferedFrames);
                if (avail > 0)
                {
                    int firstFrames = Math.Min(avail, _capacityFrames - _readFrame);
                    _buffer.AsSpan(_readFrame * 2, firstFrames * 2).CopyTo(destInterleavedStereo.Slice(0, firstFrames * 2));
                    int remFrames = avail - firstFrames;
                    if (remFrames > 0)
                        _buffer.AsSpan(0, remFrames * 2).CopyTo(destInterleavedStereo.Slice(firstFrames * 2, remFrames * 2));

                    _readFrame = (_readFrame + avail) % _capacityFrames;
                    _bufferedFrames -= avail;
                    _lastL = destInterleavedStereo[(avail - 1) * 2];
                    _lastR = destInterleavedStereo[(avail - 1) * 2 + 1];
                }

                if (avail < requestedFrames)
                {
                    int missing = requestedFrames - avail;
                    const int fadeFrames = 8;
                    if (_lastL == 0f && _lastR == 0f)
                    {
                        destInterleavedStereo.Slice(avail * 2).Clear();
                    }
                    else
                    {
                        for (int f = 0; f < missing; f++)
                        {
                            int idx = (avail + f) * 2;
                            if (f < fadeFrames - 1)
                            {
                                float scale = (float)(fadeFrames - 1 - f) / fadeFrames;
                                destInterleavedStereo[idx] = _lastL * scale;
                                destInterleavedStereo[idx + 1] = _lastR * scale;
                            }
                            else
                            {
                                destInterleavedStereo[idx] = 0f;
                                destInterleavedStereo[idx + 1] = 0f;
                            }
                        }

                        if (missing >= fadeFrames)
                        {
                            _lastL = 0f;
                            _lastR = 0f;
                        }
                        else
                        {
                            _lastL = destInterleavedStereo[(requestedFrames - 1) * 2];
                            _lastR = destInterleavedStereo[(requestedFrames - 1) * 2 + 1];
                        }
                    }
                }
            }
        }
    }
}
