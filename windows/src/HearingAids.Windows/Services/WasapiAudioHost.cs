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
/// configured Virtual Mic cable using zero-drop StreamingMicResampler.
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
        highWatermarkFrames: 1920 // 40 ms
    );

    private readonly object _lifecycleGate = new();
    private MMDevice? _mainDevice;
    private MMDevice? _chatDevice;
    private MMDevice? _virtualMicDevice;
    private WasapiLoopbackCapture? _mainCapture;
    private WasapiLoopbackCapture? _chatCapture;
    private WasapiOut? _virtualMicRender;
    private CancellationTokenSource? _clockCts;
    private Thread? _clockThread;
    private string? _activeMainId;
    private string? _activeChatId;
    private string? _activeMicId;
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
            _activeMainId = mainDeviceId;
            _activeChatId = chatDeviceId;
            _activeMicId = virtualMicDeviceId;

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
                    _mainDevice = enumerator.GetDevice(mainDeviceId);
                    _mainCapture = StartLoopback(_mainDevice, _mainConverter, isMain: true);
                }
                catch (Exception ex)
                {
                    SafeDisposeDevice(ref _mainDevice);
                    WarningRaised?.Invoke($"Main/Game capture failed: {ex.Message}");
                }
            }

            // 2. Optional Chat / Discord loopback capture (skip if empty or same as Main)
            if (!string.IsNullOrWhiteSpace(chatDeviceId) &&
                !string.Equals(chatDeviceId, mainDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    _chatDevice = enumerator.GetDevice(chatDeviceId);
                    _chatCapture = StartLoopback(_chatDevice, _chatConverter, isMain: false);
                }
                catch (Exception ex)
                {
                    SafeDisposeDevice(ref _chatDevice);
                    WarningRaised?.Invoke($"Chat/Discord capture failed: {ex.Message}");
                }
            }

            // 3. Optional Virtual Mic render output (writes incoming iPhone voice into virtual cable input)
            if (!string.IsNullOrWhiteSpace(virtualMicDeviceId))
            {
                try
                {
                    _virtualMicDevice = enumerator.GetDevice(virtualMicDeviceId);
                    var mixFormat = _virtualMicDevice.AudioClient.MixFormat;
                    var provider = new RingBufferWaveProvider(_micRingBuffer, mixFormat);
                    _virtualMicRender = new WasapiOut(_virtualMicDevice, AudioClientShareMode.Shared, useEventSync: true, latency: 20);
                    _virtualMicRender.Init(provider);
                    _virtualMicRender.Play();
                }
                catch (Exception ex)
                {
                    SafeDisposeDevice(ref _virtualMicDevice);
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
            {
                WarningRaised?.Invoke($"{(isMain ? "Main" : "Chat")} loopback interrupted ({args.Exception.Message}) — attempting recovery.");
                ScheduleCaptureRecovery();
            }
        };

        capture.StartRecording();
        return capture;
    }

    private void ScheduleCaptureRecovery()
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(500).ConfigureAwait(false);
            string? mainId;
            string? chatId;
            string? micId;
            lock (_lifecycleGate)
            {
                if (!_running) return;
                mainId = _activeMainId;
                chatId = _activeChatId;
                micId = _activeMicId;
            }
            Start(mainId, chatId, micId);
        });
    }

    private void RunSteadyClockLoop(CancellationToken ct)
    {
        bool timerPeriodRaised = timeBeginPeriod(1) == 0;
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
            if (timerPeriodRaised)
                _ = timeEndPeriod(1);
        }
    }

    private static PcmEncoding ResolvePcmEncoding(WaveFormat wf)
    {
        if (wf.Encoding == WaveFormatEncoding.IeeeFloat)
            return PcmEncoding.IeeeFloat32;

        if (wf is WaveFormatExtensible ext)
        {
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

        SafeDisposeDevice(ref _mainDevice);
        SafeDisposeDevice(ref _chatDevice);
        SafeDisposeDevice(ref _virtualMicDevice);
    }

    private static void SafeDisposeCapture(ref WasapiLoopbackCapture? capture)
    {
        if (capture is null) return;
        try { capture.StopRecording(); } catch { }
        try { capture.Dispose(); } catch { }
        capture = null;
    }

    private static void SafeDisposeDevice(ref MMDevice? device)
    {
        if (device is null) return;
        try { device.Dispose(); } catch { }
        device = null;
    }

    public bool IsRunning
    {
        get { lock (_lifecycleGate) return _running; }
    }

    public void Dispose() => Stop();

    /// <summary>
    /// Zero-drop, allocation-free pull provider backed by StreamingMicResampler.
    /// Matches the virtual cable's native WASAPI mix format (including 44.1/48/96 kHz & multi-channel).
    /// </summary>
    private sealed class RingBufferWaveProvider : IWaveProvider
    {
        private readonly StreamingMicResampler _resampler;
        private readonly int _targetChannels;
        private float[] _floatScratch = new float[2048];

        public RingBufferWaveProvider(PcmRingBuffer ring, WaveFormat mixFormat)
        {
            _targetChannels = Math.Max(1, mixFormat.Channels);
            _resampler = new StreamingMicResampler(ring, mixFormat.SampleRate, _targetChannels);
            // Use standard IEEE float matching the endpoint's sample rate & channel count (2ch or exact mixFormat).
            WaveFormat = mixFormat.Encoding == WaveFormatEncoding.Extensible && mixFormat.Channels > 2
                ? mixFormat
                : WaveFormat.CreateIeeeFloatWaveFormat(mixFormat.SampleRate, _targetChannels);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(byte[] buffer, int offset, int count)
        {
            int bytesPerFrame = sizeof(float) * _targetChannels;
            int requestedOutFrames = count / bytesPerFrame;
            if (requestedOutFrames <= 0) return 0;

            int totalFloats = requestedOutFrames * _targetChannels;
            if (_floatScratch.Length < totalFloats)
                _floatScratch = new float[Math.Max(totalFloats, _floatScratch.Length * 2)];

            _resampler.ReadInterleavedFloat(_floatScratch.AsSpan(0, totalFloats));
            int byteCount = totalFloats * sizeof(float);
            Buffer.BlockCopy(_floatScratch, 0, buffer, offset, byteCount);
            return byteCount;
        }
    }
}
