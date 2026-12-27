using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using HearingAids.Core.Audio;
using HearingAids.Core.AudioRouting;
using HearingAids.Core.Controller;
using HearingAids.Core.Protocol;

namespace HearingAids.E2EHarness;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly object StdoutLock = new();

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: HearingAids.E2EHarness <serve|recover-only|eval-audio|bench> [options]");
            return 2;
        }

        string cmd = args[0];
        var opts = ParseOptions(args.Skip(1).ToArray());

        return cmd switch
        {
            "serve" => await RunServeAsync(opts).ConfigureAwait(false),
            "recover-only" => RunRecoverOnly(opts),
            "eval-audio" => RunEvalAudio(),
            "bench" => RunBenchmarks(opts),
            _ => 2
        };
    }

    private static void EmitEvent(object payload)
    {
        string line = JsonSerializer.Serialize(payload, JsonOpts);
        lock (StdoutLock)
        {
            Console.WriteLine(line);
            Console.Out.Flush();
        }
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith("--", StringComparison.Ordinal))
            {
                string key = args[i][2..];
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    map[key] = args[++i];
                }
                else
                {
                    map[key] = "true";
                }
            }
        }
        return map;
    }

    private static int GetInt(Dictionary<string, string> opts, string key, int fallback) =>
        opts.TryGetValue(key, out var raw) && int.TryParse(raw, out var val) ? val : fallback;

    private static bool GetBool(Dictionary<string, string> opts, string key, bool fallback) =>
        opts.TryGetValue(key, out var raw) && bool.TryParse(raw, out var val) ? val : fallback;

    private sealed class SimulatedSpeakerController : IDefaultAudioDeviceController
    {
        private readonly HashSet<string> _devices;
        public string? CurrentDefault { get; private set; }

        public SimulatedSpeakerController(string initialDevice, IEnumerable<string> existingDevices)
        {
            CurrentDefault = initialDevice;
            _devices = new HashSet<string>(existingDevices, StringComparer.OrdinalIgnoreCase);
        }

        public string? GetDefaultPlaybackDeviceId() => CurrentDefault;

        public bool TrySetDefaultPlaybackDevice(string deviceId)
        {
            if (!_devices.Contains(deviceId)) return false;
            CurrentDefault = deviceId;
            return true;
        }
    }

    private static int RunRecoverOnly(Dictionary<string, string> opts)
    {
        string restoreFile = opts.GetValueOrDefault("restore-state-file", "");
        string initialSpeaker = opts.GetValueOrDefault("initial-speaker-id", "vb-cable-game");
        string originalSpeaker = opts.GetValueOrDefault("original-speaker-id", "realtek-speakers");

        var controller = new SimulatedSpeakerController(initialSpeaker, new[] { initialSpeaker, originalSpeaker });
        var store = new JsonFileRestoreStateStore(restoreFile);
        var sm = new SpeakerRestoreStateMachine(controller, store);
        var outcome = sm.RecoverFromPriorCrash();

        EmitEvent(new
        {
            @event = "crash_recovery",
            restored = outcome.Restored,
            message = outcome.Message,
            activeDevice = controller.CurrentDefault,
            stateFileExists = File.Exists(restoreFile)
        });
        return 0;
    }

    private static async Task<int> RunServeAsync(Dictionary<string, string> opts)
    {
        int usbmuxdPort = GetInt(opts, "usbmuxd-port", 0);
        int listenPort = GetInt(opts, "port", 0);
        int bridgeTargetPort = GetInt(opts, "bridge-port", ProtocolConstants.DefaultBridgeTcpPort);
        int heartbeatMs = GetInt(opts, "heartbeat-ms", 150);
        int timeoutMs = GetInt(opts, "timeout-ms", 500);
        bool autoSwitch = GetBool(opts, "auto-switch", true);
        bool crashAfterConnect = GetBool(opts, "crash-after-connect", false);
        string restoreFile = opts.GetValueOrDefault("restore-state-file", Path.Combine(Path.GetTempPath(), $"ha-e2e-{Guid.NewGuid():N}.json"));
        string initialSpeaker = opts.GetValueOrDefault("initial-speaker-id", "realtek-speakers");
        string virtualMain = opts.GetValueOrDefault("virtual-main-id", "vb-cable-game");

        byte savedGameGain = (byte)GetInt(opts, "game-gain", 100);
        byte savedChatGain = (byte)GetInt(opts, "chat-gain", 100);
        byte savedMasterGain = (byte)GetInt(opts, "master-gain", 100);
        MicMode savedMicMode = (MicMode)GetInt(opts, "mic-mode", (int)MicMode.IPhoneMic);
        bool savedMicMuted = GetBool(opts, "mic-muted", false);

        var speakerCtrl = new SimulatedSpeakerController(initialSpeaker, new[] { initialSpeaker, virtualMain });
        var restoreStore = new JsonFileRestoreStateStore(restoreFile);
        var speakerSm = new SpeakerRestoreStateMachine(speakerCtrl, restoreStore);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        TcpClient? tcp = null;
        TcpListener? listener = null;
        int connectedDeviceId = 0;

        try
        {
            if (usbmuxdPort > 0)
            {
                // Run full Apple usbmuxd Listen -> multi-device USB discovery -> Connect(htons(port)) flow!
                var result = await ConnectViaMockUsbmuxdAsync(usbmuxdPort, (ushort)bridgeTargetPort, cts.Token).ConfigureAwait(false);
                if (result is null)
                {
                    EmitEvent(new { @event = "error", message = "Failed to connect via usbmuxd" });
                    return 1;
                }
                tcp = result.Value.Client;
                connectedDeviceId = result.Value.DeviceId;
            }
            else
            {
                listener = new TcpListener(IPAddress.Loopback, listenPort);
                listener.Start();
                int actualPort = ((IPEndPoint)listener.LocalEndpoint).Port;
                EmitEvent(new { @event = "ready", port = actualPort });
                tcp = await listener.AcceptTcpClientAsync(cts.Token).ConfigureAwait(false);
                tcp.NoDelay = true;
            }

            var sw = speakerSm.OnBridgeConnected(virtualMain, autoSwitch);
            EmitEvent(new
            {
                @event = "connected",
                deviceId = connectedDeviceId,
                speakerSwitched = sw.Switched,
                activeSpeaker = speakerCtrl.CurrentDefault,
                restoreFileExists = File.Exists(restoreFile)
            });

            if (crashAfterConnect)
            {
                // Simulate hard SIGKILL crash leaving restore-state.json on disk.
                Environment.Exit(137);
            }

            var watchdog = new GamepadWatchdog(TimeSpan.FromMilliseconds(timeoutMs));
            var disconnectedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

            await using var session = new BridgeProtocolSession(
                tcp.GetStream(),
                EndpointRole.WindowsHost,
                heartbeatInterval: TimeSpan.FromMilliseconds(heartbeatMs),
                heartbeatTimeout: TimeSpan.FromMilliseconds(timeoutMs));

            session.MessageReceived += msg =>
            {
                var now = DateTimeOffset.UtcNow;
                switch (msg)
                {
                    case HelloMessage h:
                        EmitEvent(new { @event = "hello", sampleRate = h.SampleRate, downChannels = h.DownChannels, role = (int)h.Role });
                        break;

                    case HeartbeatMessage hb:
                        watchdog.OnHeartbeat(now);
                        // Echo heartbeat timestamp back for live RTT benchmarking.
                        _ = session.SendAsync(new HeartbeatMessage(hb.TimestampMs));
                        break;

                    case GamepadStateMessage gp:
                        watchdog.OnGamepadPacket(gp, now);
                        EmitEvent(new
                        {
                            @event = "gamepad",
                            buttons = (ushort)gp.Buttons,
                            lt = gp.LeftTrigger,
                            rt = gp.RightTrigger,
                            lx = gp.LeftThumbX,
                            ly = gp.LeftThumbY,
                            rx = gp.RightThumbX,
                            ry = gp.RightThumbY
                        });
                        // Echo rumble proportional to triggers so E2E verifies full bidirectional loop.
                        _ = session.SendAsync(new RumbleStateMessage(gp.LeftTrigger, gp.RightTrigger, 0));
                        break;

                    case AudioUpMessage au:
                        EmitEvent(new { @event = "audio_up", bytes = au.PcmBytes.Length });
                        break;

                    case ControlSyncMessage cs:
                        if (!cs.TelemetryOnly)
                        {
                            savedMicMode = cs.MicMode;
                            savedMicMuted = cs.MicMuted;
                            savedGameGain = cs.GameGain;
                            savedChatGain = cs.ChatGain;
                            savedMasterGain = cs.MasterGain;
                        }
                        EmitEvent(new
                        {
                            @event = "control_sync",
                            telemetryOnly = cs.TelemetryOnly,
                            effectiveMicMode = (int)savedMicMode,
                            effectiveMicMuted = savedMicMuted,
                            effectiveGameGain = savedGameGain,
                            effectiveChatGain = savedChatGain,
                            effectiveMasterGain = savedMasterGain,
                            routeName = cs.RouteName,
                            controllerName = cs.ControllerName,
                            profile = (int)cs.BluetoothProfile,
                            category = (int)cs.SessionCategory
                        });
                        break;
                }
            };

            session.Disconnected += reason =>
            {
                disconnectedTcs.TrySetResult(reason);
            };

            session.Start();
            await session.SendAsync(new ControlSyncMessage(
                savedMicMode, savedGameGain, savedChatGain, savedMasterGain,
                savedMicMuted, false, AudioSessionCategoryState.Unknown, BluetoothProfileState.Unknown,
                "", "", TelemetryOnly: false)).ConfigureAwait(false);

            // Watchdog monitor loop
            using var wdTimer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
            var wdTask = Task.Run(async () =>
            {
                try
                {
                    while (!disconnectedTcs.Task.IsCompleted && await wdTimer.WaitForNextTickAsync(cts.Token).ConfigureAwait(false))
                    {
                        if (watchdog.CheckTimeout(DateTimeOffset.UtcNow, out var neutral))
                        {
                            EmitEvent(new { @event = "gamepad_timeout_neutralized", buttons = (ushort)neutral.Buttons, lx = neutral.LeftThumbX });
                        }
                    }
                }
                catch (OperationCanceledException) { }
            });

            string disconnectReason = await disconnectedTcs.Task.WaitAsync(cts.Token).ConfigureAwait(false);
            var forcedNeutral = watchdog.ForceNeutral();
            EmitEvent(new { @event = "gamepad_neutralized_on_disconnect", buttons = (ushort)forcedNeutral.Buttons, lx = forcedNeutral.LeftThumbX });

            var restore = speakerSm.OnBridgeDisconnected();
            EmitEvent(new
            {
                @event = "disconnected",
                reason = disconnectReason,
                speakerRestored = restore.Restored,
                activeSpeaker = speakerCtrl.CurrentDefault,
                restoreFileExists = File.Exists(restoreFile)
            });

            await wdTask.ConfigureAwait(false);
            return 0;
        }
        finally
        {
            tcp?.Dispose();
            listener?.Stop();
        }
    }

    private static async Task<(TcpClient Client, int DeviceId)?> ConnectViaMockUsbmuxdAsync(
        int usbmuxdPort,
        ushort deviceBridgePort,
        CancellationToken ct)
    {
        using var listenTcp = new TcpClient { NoDelay = true };
        await listenTcp.ConnectAsync(IPAddress.Loopback, usbmuxdPort, ct).ConfigureAwait(false);
        using var listenStream = listenTcp.GetStream();

        byte[] listenPkt = UsbmuxdProtocol.BuildListenPacket(1);
        await listenStream.WriteAsync(listenPkt, ct).ConfigureAwait(false);

        var ack = await ReadUsbmuxdPacketAsync(listenStream, ct).ConfigureAwait(false);
        if (ack is not UsbmuxdResult { ResultCode: 0 })
            return null;

        var discoveredUsb = new List<UsbmuxdDeviceAttached>();
        uint tag = 2;

        // Read incoming Attached events and attempt Connect on each USB device (skipping Wi-Fi & non-listening devices).
        while (!ct.IsCancellationRequested)
        {
            if (listenStream.DataAvailable || discoveredUsb.Count == 0)
            {
                var msg = await ReadUsbmuxdPacketAsync(listenStream, ct).ConfigureAwait(false);
                if (msg is UsbmuxdDeviceAttached attached)
                {
                    EmitEvent(new { @event = "usbmuxd_attached", deviceId = attached.DeviceId, isUsb = attached.IsUsb, serial = attached.SerialNumber });
                    if (attached.IsUsb)
                        discoveredUsb.Add(attached);
                }
                else if (msg is null)
                {
                    break;
                }
            }

            foreach (var dev in discoveredUsb.OrderBy(d => d.DeviceId))
            {
                var connTcp = new TcpClient { NoDelay = true };
                try
                {
                    await connTcp.ConnectAsync(IPAddress.Loopback, usbmuxdPort, ct).ConfigureAwait(false);
                    var connStream = connTcp.GetStream();
                    byte[] connectPkt = UsbmuxdProtocol.BuildConnectPacket(tag++, dev.DeviceId, deviceBridgePort);
                    await connStream.WriteAsync(connectPkt, ct).ConfigureAwait(false);
                    var res = await ReadUsbmuxdPacketAsync(connStream, ct).ConfigureAwait(false);
                    if (res is UsbmuxdResult { ResultCode: 0 })
                    {
                        return (connTcp, dev.DeviceId);
                    }
                    int code = res is UsbmuxdResult r ? r.ResultCode : -1;
                    EmitEvent(new { @event = "usbmuxd_connect_rejected", deviceId = dev.DeviceId, resultCode = code });
                    connTcp.Dispose();
                }
                catch
                {
                    connTcp.Dispose();
                }
            }

            await Task.Delay(50, ct).ConfigureAwait(false);
        }

        return null;
    }

    private static async Task<UsbmuxdMessage?> ReadUsbmuxdPacketAsync(NetworkStream stream, CancellationToken ct)
    {
        var header = new byte[UsbmuxdProtocol.HeaderLength];
        if (!await ReadExactAsync(stream, header, ct).ConfigureAwait(false)) return null;
        uint total = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4));
        if (total < UsbmuxdProtocol.HeaderLength) return null;
        var payload = new byte[total - UsbmuxdProtocol.HeaderLength];
        if (!await ReadExactAsync(stream, payload, ct).ConfigureAwait(false)) return null;
        return UsbmuxdProtocol.ParsePlistPayload(Encoding.UTF8.GetString(payload));
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buf, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buf.Length)
        {
            int n = await stream.ReadAsync(buf.AsMemory(offset, buf.Length - offset), ct).ConfigureAwait(false);
            if (n == 0) return false;
            offset += n;
        }
        return true;
    }

    private static int RunEvalAudio()
    {
        string inputJson = Console.In.ReadToEnd();
        using var doc = JsonDocument.Parse(inputJson);
        var root = doc.RootElement;
        string mode = root.GetProperty("mode").GetString()!;

        switch (mode)
        {
            case "convert_and_mix":
            {
                int srcRate = root.GetProperty("sourceSampleRate").GetInt32();
                int srcChannels = root.GetProperty("sourceChannels").GetInt32();
                byte gameGain = root.GetProperty("gameGain").GetByte();
                byte chatGain = root.GetProperty("chatGain").GetByte();
                byte masterGain = root.GetProperty("masterGain").GetByte();
                int chunkFrames = root.TryGetProperty("chunkFrames", out var cf) ? cf.GetInt32() : 480;

                byte[] mainRaw = Convert.FromBase64String(root.GetProperty("mainFloat32Base64").GetString()!);
                byte[] chatRaw = root.TryGetProperty("chatFloat32Base64", out var cb)
                    ? Convert.FromBase64String(cb.GetString()!)
                    : Array.Empty<byte>();

                var mainConv = new AudioFormatConverter();
                var chatConv = new AudioFormatConverter();
                var mixer = new ChatMixEngine();
                mixer.UpdateGains(gameGain, chatGain, masterGain);

                int frameBytes = srcChannels * sizeof(float);
                int totalMainFrames = mainRaw.Length / frameBytes;
                int totalChatFrames = chatRaw.Length / frameBytes;
                int maxFrames = Math.Max(totalMainFrames, totalChatFrames);

                var outSamples = new List<short>();
                var mixBuf = new short[ProtocolConstants.DownFrameSamplesPerChannel * 2];

                for (int offset = 0; offset < maxFrames; offset += chunkFrames)
                {
                    if (offset < totalMainFrames)
                    {
                        int count = Math.Min(chunkFrames, totalMainFrames - offset);
                        float[] m48 = mainConv.ConvertToStereo48kFloat(
                            mainRaw.AsSpan(offset * frameBytes, count * frameBytes),
                            srcRate, srcChannels, PcmEncoding.IeeeFloat32);
                        mixer.PushMainStereo48k(m48);
                    }

                    if (offset < totalChatFrames)
                    {
                        int count = Math.Min(chunkFrames, totalChatFrames - offset);
                        float[] c48 = chatConv.ConvertToStereo48kFloat(
                            chatRaw.AsSpan(offset * frameBytes, count * frameBytes),
                            srcRate, srcChannels, PcmEncoding.IeeeFloat32);
                        mixer.PushChatStereo48k(c48);
                    }

                    while (mixer.MainBufferedFrames >= ProtocolConstants.DownFrameSamplesPerChannel ||
                           mixer.ChatBufferedFrames >= ProtocolConstants.DownFrameSamplesPerChannel)
                    {
                        mixer.MixNextFrame(mixBuf);
                        outSamples.AddRange(mixBuf);
                    }
                }

                byte[] pcmBytes = new byte[outSamples.Count * sizeof(short)];
                Buffer.BlockCopy(outSamples.ToArray(), 0, pcmBytes, 0, pcmBytes.Length);
                EmitEvent(new { samples = outSamples.Count, pcmInt16Base64 = Convert.ToBase64String(pcmBytes) });
                return 0;
            }

            case "mic_resampler":
            {
                int targetRate = root.GetProperty("targetSampleRate").GetInt32();
                int targetChannels = root.GetProperty("targetChannels").GetInt32();
                int blockFrames = root.GetProperty("blockFrames").GetInt32();
                int blocks = root.GetProperty("blocks").GetInt32();
                byte[] monoBytes = Convert.FromBase64String(root.GetProperty("mono48kInt16Base64").GetString()!);

                var monoSamples = new short[monoBytes.Length / 2];
                Buffer.BlockCopy(monoBytes, 0, monoSamples, 0, monoBytes.Length);

                var ring = new PcmRingBuffer(monoSamples.Length + 1024, 1, 960, 480, monoSamples.Length + 1024);
                ring.Write(monoSamples);

                var resampler = new StreamingMicResampler(ring, targetRate, targetChannels);
                var allOut = new float[blockFrames * blocks * targetChannels];
                for (int b = 0; b < blocks; b++)
                {
                    resampler.ReadInterleavedFloat(allOut.AsSpan(b * blockFrames * targetChannels, blockFrames * targetChannels));
                }

                int consumed = monoSamples.Length - ring.BufferedFrames;
                byte[] outBytes = new byte[allOut.Length * sizeof(float)];
                Buffer.BlockCopy(allOut, 0, outBytes, 0, outBytes.Length);
                EmitEvent(new
                {
                    consumedSourceSamples = consumed,
                    remainingSourceSamples = ring.BufferedFrames,
                    outputFrames = blockFrames * blocks,
                    float32Base64 = Convert.ToBase64String(outBytes)
                });
                return 0;
            }

            case "ring_drift_stall":
            {
                var ring = new PcmRingBuffer(9600, 2, 960, 480, 1680);
                // Prefill to target 960 frames, then run 1000 cycles with +1 extra frame every 10th cycle (+417 ppm drift)
                var w = new short[240 * 2];
                for (int i = 0; i < w.Length; i++) w[i] = 10000;
                for (int i = 0; i < 4; i++) ring.Write(w);

                var r = new short[240 * 2];
                var extra = new short[241 * 2];
                Array.Fill(extra, (short)10000);

                // Run 10,000 cycles (50 s simulated audio) with +1 extra frame every 10th cycle (+417 ppm drift = +1000 frames),
                // crossing highWatermark (1680) from initial 960 prefill and verifying steady drift-drop clamping.
                for (int c = 0; c < 10000; c++)
                {
                    ring.Write(c % 10 == 0 ? extra : w);
                    ring.Read(r);
                }

                int bufferedAfterDrift = ring.BufferedFrames;
                long dropsAfterDrift = ring.DriftDropCount;

                // Now simulate 120 ms USB stall burst (5760 frames dumped at once)
                var stallBurst = new short[5760 * 2];
                Array.Fill(stallBurst, (short)12000);
                ring.Write(stallBurst);
                ring.Read(r);
                int bufferedAfterStallRead = ring.BufferedFrames;

                EmitEvent(new
                {
                    bufferedAfterDrift,
                    dropsAfterDrift,
                    bufferedAfterStallRead,
                    totalDriftDrops = ring.DriftDropCount,
                    underruns = ring.UnderrunCount
                });
                return 0;
            }

            default:
                return 2;
        }
    }

    private static int RunBenchmarks(Dictionary<string, string> opts)
    {
        int iterations = GetInt(opts, "iterations", 2000);

        // 1. Protocol codec (960B AudioDown encode + decode)
        var audioMsg = new AudioDownMessage(new byte[ProtocolConstants.DownFrameBytes]);
        var decoder = new FrameDecoder();
        var codecAudioStats = Measure(iterations, i =>
        {
            byte[] encoded = FrameCodec.Encode(audioMsg, (uint)i);
            decoder.Append(encoded);
            decoder.TryReadFrame(out _);
        });

        // 2. Protocol codec (GamepadState encode + decode)
        var gpMsg = new GamepadStateMessage(GamepadButtons.A | GamepadButtons.LeftShoulder, 200, 150, -16000, 16000, 8000, -8000);
        var codecGamepadStats = Measure(iterations, i =>
        {
            byte[] encoded = FrameCodec.Encode(gpMsg, (uint)i);
            decoder.Append(encoded);
            decoder.TryReadFrame(out _);
        });

        // 3. ChatMix 5 ms stereo frame (240 frames * 2 channels, dual sources + soft limiter)
        var mixer = new ChatMixEngine();
        mixer.UpdateGains(90, 85, 100);
        var srcFrame = new float[ProtocolConstants.DownFrameSamplesPerChannel * 2];
        for (int k = 0; k < srcFrame.Length; k++) srcFrame[k] = 0.65f * MathF.Sin(k * 0.05f);
        var outFrame = new short[ProtocolConstants.DownFrameSamplesPerChannel * 2];
        var chatMixStats = Measure(iterations, _ =>
        {
            mixer.PushMainStereo48k(srcFrame);
            mixer.PushChatStereo48k(srcFrame);
            mixer.MixNextFrame(outFrame);
        });

        // 4. StreamingMicResampler 48 kHz -> 44.1 kHz stereo (440-frame pulls)
        var micRing = new PcmRingBuffer(9600, 1, 960, 480, 1920);
        var micIn = new short[480];
        for (int k = 0; k < micIn.Length; k++) micIn[k] = (short)(12000 * MathF.Sin(k * 0.1f));
        var resampler = new StreamingMicResampler(micRing, 44100, 2);
        var micOut = new float[440 * 2];
        var resamplerStats = Measure(iterations, _ =>
        {
            micRing.Write(micIn);
            resampler.ReadInterleavedFloat(micOut);
        });

        // 5. PcmRingBuffer 48 kHz stereo write + read (240 frames)
        var stereoRing = new PcmRingBuffer(9600, 2, 960, 480, 1680);
        var stereoIn = new short[240 * 2];
        var stereoOut = new short[240 * 2];
        var ringStats = Measure(iterations, _ =>
        {
            stereoRing.Write(stereoIn);
            stereoRing.Read(stereoOut);
        });

        EmitEvent(new
        {
            platform = "windows-dotnet8",
            iterations,
            benchmarks = new
            {
                protocol_codec_audio_down = codecAudioStats,
                protocol_codec_gamepad = codecGamepadStats,
                chatmix_5ms_frame = chatMixStats,
                streaming_mic_resampler_44100 = resamplerStats,
                ring_buffer_stereo_48k = ringStats
            }
        });
        return 0;
    }

    private static object Measure(int iterations, Action<int> body)
    {
        // Warmup JIT
        for (int i = 0; i < Math.Min(200, iterations); i++) body(i);

        var samplesUs = new double[iterations];
        double freqToUs = 1_000_000.0 / Stopwatch.Frequency;
        long totalStart = Stopwatch.GetTimestamp();

        for (int i = 0; i < iterations; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            body(i);
            long t1 = Stopwatch.GetTimestamp();
            samplesUs[i] = (t1 - t0) * freqToUs;
        }

        double totalSec = (Stopwatch.GetTimestamp() - totalStart) / (double)Stopwatch.Frequency;
        Array.Sort(samplesUs);

        double p50 = samplesUs[(int)(iterations * 0.50)];
        double p95 = samplesUs[Math.Min(iterations - 1, (int)(iterations * 0.95))];
        double p99 = samplesUs[Math.Min(iterations - 1, (int)(iterations * 0.99))];
        double mean = samplesUs.Average();
        double opsPerSec = totalSec > 0 ? iterations / totalSec : 0;

        return new
        {
            opsPerSec = Math.Round(opsPerSec, 1),
            meanUs = Math.Round(mean, 3),
            p50Us = Math.Round(p50, 3),
            p95Us = Math.Round(p95, 3),
            p99Us = Math.Round(p99, 3)
        };
    }
}
