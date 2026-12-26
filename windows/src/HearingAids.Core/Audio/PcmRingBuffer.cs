namespace HearingAids.Core.Audio;

/// <summary>
/// Thread-safe PCM ring buffer supporting multi-channel interleaved 16-bit audio,
/// smooth underrun fade-to-zero, overflow latency clamping, fast stall recovery,
/// and gentle clock-drift compensation (1-frame drop above high watermark,
/// 1-frame hold below low watermark).
/// </summary>
public sealed class PcmRingBuffer
{
    private readonly object _gate = new();
    private readonly short[] _buffer;
    private readonly int _capacityFrames;
    private readonly int _channels;
    private readonly int _targetFrames;
    private readonly int _lowWatermarkFrames;
    private readonly int _highWatermarkFrames;
    private readonly short[] _lastOutputFrame;

    private int _readFrame;
    private int _writeFrame;
    private int _bufferedFrames;
    private long _underrunCount;
    private long _overflowDropFrames;
    private long _driftDropCount;
    private long _driftInsertCount;

    public PcmRingBuffer(
        int capacityFrames,
        int channels,
        int targetFrames,
        int lowWatermarkFrames,
        int highWatermarkFrames)
    {
        if (capacityFrames <= 0) throw new ArgumentOutOfRangeException(nameof(capacityFrames));
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));
        if (lowWatermarkFrames < 0 || lowWatermarkFrames > highWatermarkFrames || highWatermarkFrames > capacityFrames)
            throw new ArgumentOutOfRangeException(nameof(lowWatermarkFrames), "Watermarks must satisfy 0 <= low <= high <= capacity.");

        _capacityFrames = capacityFrames;
        _channels = channels;
        _targetFrames = Math.Clamp(targetFrames, lowWatermarkFrames, highWatermarkFrames);
        _lowWatermarkFrames = lowWatermarkFrames;
        _highWatermarkFrames = highWatermarkFrames;
        _buffer = new short[capacityFrames * channels];
        _lastOutputFrame = new short[channels];
    }

    public int CapacityFrames => _capacityFrames;
    public int Channels => _channels;
    public int TargetFrames => _targetFrames;

    public int BufferedFrames
    {
        get { lock (_gate) return _bufferedFrames; }
    }

    public long UnderrunCount => Volatile.Read(ref _underrunCount);
    public long OverflowDropFrames => Volatile.Read(ref _overflowDropFrames);
    public long DriftDropCount => Volatile.Read(ref _driftDropCount);
    public long DriftInsertCount => Volatile.Read(ref _driftInsertCount);

    public void Clear()
    {
        lock (_gate)
        {
            _readFrame = 0;
            _writeFrame = 0;
            _bufferedFrames = 0;
            Array.Clear(_lastOutputFrame);
        }
    }

    public void Write(ReadOnlySpan<short> interleavedSamples)
    {
        if (interleavedSamples.IsEmpty) return;
        if (interleavedSamples.Length % _channels != 0)
            throw new ArgumentException($"Sample count {interleavedSamples.Length} must be a multiple of channel count {_channels}.", nameof(interleavedSamples));

        int incomingFrames = interleavedSamples.Length / _channels;
        lock (_gate)
        {
            if (incomingFrames >= _capacityFrames)
            {
                int skipFrames = incomingFrames - _capacityFrames;
                _overflowDropFrames += skipFrames + _bufferedFrames;
                _readFrame = 0;
                _writeFrame = 0;
                _bufferedFrames = 0;
                interleavedSamples = interleavedSamples.Slice(skipFrames * _channels);
                incomingFrames = _capacityFrames;
            }
            else if (_bufferedFrames + incomingFrames > _capacityFrames)
            {
                int drop = (_bufferedFrames + incomingFrames) - _capacityFrames;
                _readFrame = (_readFrame + drop) % _capacityFrames;
                _bufferedFrames -= drop;
                _overflowDropFrames += drop;
            }

            int firstPartFrames = Math.Min(incomingFrames, _capacityFrames - _writeFrame);
            int firstPartSamples = firstPartFrames * _channels;
            interleavedSamples.Slice(0, firstPartSamples).CopyTo(_buffer.AsSpan(_writeFrame * _channels, firstPartSamples));

            int remainingFrames = incomingFrames - firstPartFrames;
            if (remainingFrames > 0)
            {
                int remainingSamples = remainingFrames * _channels;
                interleavedSamples.Slice(firstPartSamples, remainingSamples).CopyTo(_buffer.AsSpan(0, remainingSamples));
            }

            _writeFrame = (_writeFrame + incomingFrames) % _capacityFrames;
            _bufferedFrames += incomingFrames;
        }
    }

    public void Read(Span<short> destinationInterleaved)
    {
        if (destinationInterleaved.IsEmpty) return;
        if (destinationInterleaved.Length % _channels != 0)
            throw new ArgumentException($"Destination length {destinationInterleaved.Length} must be a multiple of {_channels}.", nameof(destinationInterleaved));

        int requestedFrames = destinationInterleaved.Length / _channels;
        lock (_gate)
        {
            // Fast stall recovery: if a burst pushed latency past 2x high watermark, snap cleanly back near target.
            int fastTrimThreshold = _highWatermarkFrames * 2;
            if (_highWatermarkFrames > 0 &&
                _bufferedFrames > fastTrimThreshold &&
                _bufferedFrames > requestedFrames + _targetFrames)
            {
                int excess = _bufferedFrames - (requestedFrames + _targetFrames);
                _readFrame = (_readFrame + excess) % _capacityFrames;
                _bufferedFrames -= excess;
                _driftDropCount += excess;
            }

            bool dropOne = _bufferedFrames > _highWatermarkFrames && _bufferedFrames >= requestedFrames + 1;
            bool insertOne = !dropOne && _bufferedFrames > 0 && _bufferedFrames < _lowWatermarkFrames && requestedFrames >= 2 && _bufferedFrames >= requestedFrames - 1;

            int outIdx = 0;
            if (insertOne)
            {
                int realFrames = requestedFrames - 1;
                ReadRealFramesLocked(destinationInterleaved.Slice(0, realFrames * _channels), realFrames);
                _lastOutputFrame.CopyTo(destinationInterleaved.Slice(realFrames * _channels, _channels));
                _driftInsertCount++;
                return;
            }

            int available = Math.Min(requestedFrames, _bufferedFrames);
            if (available > 0)
            {
                ReadRealFramesLocked(destinationInterleaved.Slice(0, available * _channels), available);
                outIdx = available;
            }

            if (dropOne)
            {
                _readFrame = (_readFrame + 1) % _capacityFrames;
                _bufferedFrames--;
                _driftDropCount++;
            }

            if (outIdx < requestedFrames)
            {
                _underrunCount++;
                int missing = requestedFrames - outIdx;
                const int fadeFrames = 8;
                for (int f = 0; f < missing; f++)
                {
                    int destBase = (outIdx + f) * _channels;
                    if (f < fadeFrames - 1)
                    {
                        float scale = (float)(fadeFrames - 1 - f) / fadeFrames;
                        for (int ch = 0; ch < _channels; ch++)
                        {
                            short faded = (short)MathF.Round(_lastOutputFrame[ch] * scale);
                            destinationInterleaved[destBase + ch] = faded;
                        }
                    }
                    else
                    {
                        destinationInterleaved.Slice(destBase, _channels).Clear();
                    }
                }

                if (missing >= fadeFrames)
                {
                    Array.Clear(_lastOutputFrame);
                }
                else
                {
                    int lastBase = (requestedFrames - 1) * _channels;
                    for (int ch = 0; ch < _channels; ch++)
                        _lastOutputFrame[ch] = destinationInterleaved[lastBase + ch];
                }
            }
        }
    }

    private void ReadRealFramesLocked(Span<short> dest, int frames)
    {
        int firstPartFrames = Math.Min(frames, _capacityFrames - _readFrame);
        int firstPartSamples = firstPartFrames * _channels;
        _buffer.AsSpan(_readFrame * _channels, firstPartSamples).CopyTo(dest.Slice(0, firstPartSamples));

        int remainingFrames = frames - firstPartFrames;
        if (remainingFrames > 0)
        {
            int remainingSamples = remainingFrames * _channels;
            _buffer.AsSpan(0, remainingSamples).CopyTo(dest.Slice(firstPartSamples, remainingSamples));
        }

        _readFrame = (_readFrame + frames) % _capacityFrames;
        _bufferedFrames -= frames;

        int lastBase = (frames - 1) * _channels;
        for (int ch = 0; ch < _channels; ch++)
            _lastOutputFrame[ch] = dest[lastBase + ch];
    }
}
