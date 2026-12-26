using System.Diagnostics;
using System.Runtime.InteropServices;
using HearingAids.Core.Audio;
using HearingAids.Core.Protocol;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace HearingAids.Windows.Services;

public sealed record AudioDeviceOption(string Id, string FriendlyName, bool IsVirtualHint)
{
    public override string ToString() => FriendlyName;
}

/// <summary>
/// Manages Windows WASAPI loopback captures (Main/Game + optional Chat/Discord),
/// steady 5 ms ChatMix PCM packet generation, and WASAPI render output into the
/// configured Virtual Mic cable for Discord/apps.
/// </summary>
public sealed class WasapiAudioHost : IDisposable
{
    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);

    private readonly ChatMixEngine _mixer = new();
    private readonly AudioFormatConverter _mainConverter = new();
    private readonly AudioFormatConverter _chatConverter = new();
    private readonly PcmRingBuffer _micRingBuffer = new(
        capacityFrames: 9600,     // 200 ms @ 48 kHz mono
        channels: 1,
        targetFrames: 960,        // 20 ms nominal
        lowWatermarkFrames: 480,  // 10 ms
        highWatermarkFrames: 1680 // 35 ms
    );

    private readonly object _lifecycleGate = new();
    private WasapiLoopbackCapture? _mainCapture;
    private WasapiLoopbackCapture? _chatCapture;
    private WasapiOut? _virtualMicRender;
    private CancellationTokenSource? _clockCts;
    private Thread? _clockThread;
    private bool _running;

    public event Action<byte[]>? DownlinkFrameReady;
    public event Action<string>? WarningRaised;

    public static IReadOnlyList<AudioDeviceOption> EnumeratePlaybackDevices()
    {
        var list = new List<AudioDeviceOption>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (dev)
                {
                    string name = dev.FriendlyName;
                    bool isVirtual = IsLikelyVirtualDevice(name);
                    list.Add(new AudioDeviceOption(dev.ID, name, isVirtual));
                }
            }
        }
        catch
        {
            // Return empty list if audio subsystem is temporarily unavailable.
        }

        return list.OrderBy(d => d.FriendlyName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static bool IsLikelyVirtualDevice(string friendlyName) =>
        friendlyName.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase) ||
        friendlyName.Contains("CABLE", StringComparison.OrdinalIgnoreCase) ||
        friendlyName.Contains("VoiceMeeter", StringComparison.OrdinalIgnoreCase) ||
        friendlyName.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
        friendlyName.Contains("Hi-Fi", StringComparison.OrdinalIgnoreCase);

    public void UpdateGains(byte gameGain, byte chatGain, byte masterGain)
    {
        _mixer.UpdateGains(gameGain, chatGain, masterGain);
    }

    public void PushIncomingMicAudio(ReadOnlySpan<byte> mono48kInt16Bytes)
    {
        if (mono48kInt16Bytes.IsEmpty || mono48kInt16Bytes.Length % 2 != 0)
            return;

        var samples = MemoryMarshal.Cast<byte, short>(mono48kInt16Bytes);
        _micRingBuffer.Write(samples);
    }

    public void Start(string? mainDeviceId, string? chatDeviceId, string? virtualMicDeviceId)
    {
        lock (_lifecycleGate)
        {
            StopLocked();
            _mixer.Clear();
            _mainConverter.Reset();
            _chatConverter.Reset();
            _micRingBuffer.Clear();

            using var enumerator = new MMDeviceEnumerator();

            // 1. Main / Game loopback capture
            if (!string.IsNullOrWhiteSpace(mainDeviceId))
            {
                try
                {
                    var mainDev = enumerator.GetDevice(mainDeviceId);
                    _mainCapture = StartLoopback(mainDev, _mainConverter, isMain: true);
                }
                catch (Exception ex)
                {
                    WarningRaised?.Invoke($"Main/Game capture failed: {ex.Message}");
                }
            }

            // 2. Optional Chat / Discord loopback capture (skip if empty or same as Main)
            if (!string.IsNullOrWhiteSpace(chatDeviceId) &&
                !string.Equals(chatDeviceId, mainDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var chatDev = enumerator.GetDevice(chatDeviceId);
                    _chatCapture = StartLoopback(chatDev, _chatConverter, isMain: false);
                }
                catch (Exception ex)
                {
                    WarningRaised?.Invoke($"Chat/Discord capture failed: {ex.Message}");
                }
            }

            // 3. Optional Virtual Mic render output (writes incoming iPhone voice into virtual cable input)
            if (!string.IsNullOrWhiteSpace(virtualMicDeviceId))
            {
                try
                {
                    var micDev = enumerator.GetDevice(virtualMicDeviceId);
                    var mixFormat = micDev.AudioClient.MixFormat;
                    var provider = new RingBufferWaveProvider(_micRingBuffer, mixFormat.SampleRate, mixFormat.Channels);
                    _virtualMicRender = new WasapiOut(micDev, AudioClientShareMode.Shared, useEventSync: true, latency: 20);
                    _virtualMicRender.Init(provider);
                    _virtualMicRender.Play();
                }
                catch (Exception ex)
                {
                    WarningRaised?.Invoke($"Virtual Mic output failed: {ex.Message}");
                }
            }

            _clockCts = new CancellationTokenSource();
            var ct = _clockCts.Token;
            _running = true;
            _clockThread = new Thread(() => RunSteadyClockLoop(ct))
            {
                IsBackground = true,
                Name = "HearingAids-5ms-AudioClock",
                Priority = ThreadPriority.AboveNormal
            };
            _clockThread.Start();
        }
    }

    public void Stop()
    {
        lock (_lifecycleGate)
        {
            StopLocked();
        }
    }

    private WasapiLoopbackCapture StartLoopback(MMDevice device, AudioFormatConverter converter, bool isMain)
    {
        var capture = new WasapiLoopbackCapture(device);
        var wf = capture.WaveFormat;
        var encoding = ResolvePcmEncoding(wf);
        int sampleRate = wf.SampleRate;
        int channels = wf.Channels;

        capture.DataAvailable += (_, args) =>
        {
            if (args.BytesRecorded <= 0) return;
            try
            {
                float[] stereo48k = converter.ConvertToStereo48kFloat(
                    args.Buffer.AsSpan(0, args.BytesRecorded),
                    sampleRate,
                    channels,
                    encoding);

                if (isMain)
                    _mixer.PushMainStereo48k(stereo48k);
                else
                    _mixer.PushChatStereo48k(stereo48k);
            }
            catch
            {
                // Keep capture callback resilient.
            }
        };

        capture.RecordingStopped += (_, args) =>
        {
            if (args.Exception is not null)
                WarningRaised?.Invoke($"{(isMain ? "Main" : "Chat")} loopback stopped: {args.Exception.Message}");
        };

        capture.StartRecording();
        return capture;
    }

    private void RunSteadyClockLoop(CancellationToken ct)
    {
        timeBeginPeriod(1);
        try
        {
            var pcmShorts = new short[ProtocolConstants.DownFrameSamplesPerChannel * 2];
            long ticksPerFrame = Stopwatch.Frequency * ProtocolConstants.DefaultDownFrameMs / 1000;
            long nextTick = Stopwatch.GetTimestamp();

            while (!ct.IsCancellationRequested)
            {
                long now = Stopwatch.GetTimestamp();
                long remaining = nextTick - now;
                if (remaining > 0)
                {
                    double remMs = remaining * 1000.0 / Stopwatch.Frequency;
                    if (remMs > 1.5)
                        Thread.Sleep(1);
                    else
                        Thread.SpinWait(40);
                    continue;
                }

                // Prevent runaway catch-up bursts after OS sleep/hibernate.
                if (now - nextTick > ticksPerFrame * 10)
                    nextTick = now;

                nextTick += ticksPerFrame;

                _mixer.MixNextFrame(pcmShorts);
                var packetBytes = new byte[ProtocolConstants.DownFrameBytes];
                Buffer.BlockCopy(pcmShorts, 0, packetBytes, 0, packetBytes.Length);
                DownlinkFrameReady?.Invoke(packetBytes);
            }
        }
        finally
        {
            timeEndPeriod(1);
        }
    }

    private static PcmEncoding ResolvePcmEncoding(WaveFormat wf)
    {
        if (wf.Encoding == WaveFormatEncoding.IeeeFloat)
            return PcmEncoding.IeeeFloat32;

        if (wf is WaveFormatExtensible ext)
        {
            // KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = {00000003-0000-0010-8000-00aa00389b71}
            if (ext.SubFormat == new Guid("00000003-0000-0010-8000-00aa00389b71"))
                return PcmEncoding.IeeeFloat32;
        }

        return wf.BitsPerSample switch
        {
            16 => PcmEncoding.Pcm16,
            24 => PcmEncoding.Pcm24,
            32 => PcmEncoding.Pcm32,
            _ => PcmEncoding.IeeeFloat32
        };
    }

    private void StopLocked()
    {
        _running = false;
        try { _clockCts?.Cancel(); } catch { }
        if (_clockThread is not null && _clockThread.IsAlive)
        {
            try { _clockThread.Join(500); } catch { }
        }
        _clockThread = null;
        _clockCts?.Dispose();
        _clockCts = null;

        SafeDisposeCapture(ref _mainCapture);
        SafeDisposeCapture(ref _chatCapture);

        if (_virtualMicRender is not null)
        {
            try { _virtualMicRender.Stop(); } catch { }
            try { _virtualMicRender.Dispose(); } catch { }
            _virtualMicRender = null;
        }
    }

    private static void SafeDisposeCapture(ref WasapiLoopbackCapture? capture)
    {
        if (capture is null) return;
        try { capture.StopRecording(); } catch { }
        try { capture.Dispose(); } catch { }
        capture = null;
    }

    public bool IsRunning
    {
        get { lock (_lifecycleGate) return _running; }
    }

    public void Dispose() => Stop();

    private sealed class RingBufferWaveProvider : IWaveProvider
    {
        private readonly PcmRingBuffer _ring;
        private readonly AudioFormatConverter _converter = new();
        private readonly int _targetRate;
        private readonly int _targetChannels;

        public RingBufferWaveProvider(PcmRingBuffer ring, int targetRate, int targetChannels)
        {
            _ring = ring;
            _targetRate = targetRate;
            _targetChannels = targetChannels;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(targetRate, targetChannels);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(byte[] buffer, int offset, int count)
        {
            int bytesPerFrame = sizeof(float) * _targetChannels;
            int requestedOutFrames = count / bytesPerFrame;
            if (requestedOutFrames <= 0) return 0;

            int srcSamplesNeeded = Math.Max(1, (int)Math.Ceiling(requestedOutFrames * (double)ProtocolConstants.DefaultSampleRate / _targetRate));
            var mono48k = new short[srcSamplesNeeded];
            _ring.Read(mono48k);

            float[] resampled = _converter.ConvertMono48kInt16ToInterleavedFloat(mono48k, _targetRate, _targetChannels);
            int floatCount = Math.Min(resampled.Length, requestedOutFrames * _targetChannels);
            int byteCount = floatCount * sizeof(float);
            Buffer.BlockCopy(resampled, 0, buffer, offset, byteCount);

            if (byteCount < requestedOutFrames * bytesPerFrame)
                Array.Clear(buffer, offset + byteCount, requestedOutFrames * bytesPerFrame - byteCount);

            return requestedOutFrames * bytesPerFrame;
        }
    }
}
