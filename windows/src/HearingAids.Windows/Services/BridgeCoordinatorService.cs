using System.Net.Sockets;
using System.Threading.Channels;
using HearingAids.Core.AudioRouting;
using HearingAids.Core.Controller;
using HearingAids.Core.Protocol;

namespace HearingAids.Windows.Services;

public sealed record BridgeTelemetrySnapshot(
    bool IsConnected,
    string ConnectionStatus,
    string SpeakerStatus,
    string GamepadStatus,
    string ActiveRouteName,
    BluetoothProfileState BluetoothProfile,
    AudioSessionCategoryState SessionCategory,
    bool AudioSharingLikelyActive,
    string ControllerName,
    byte LastLargeRumble,
    byte LastSmallRumble);

/// <summary>
/// Orchestrates the Windows USB bridge lifecycle:
/// - usbmuxd multi-device auto-connect & instant detach detection
/// - crash-safe speaker switch (including live mid-session toggle & device changes)
/// - bounded Channel audio sender & serialized control/rumble sender (zero drops under contention, strict ordering)
/// - ViGEmBus virtual Xbox 360 + rumble + 1.5 s watchdog
/// </summary>
public sealed class BridgeCoordinatorService : IAsyncDisposable
{
    private readonly UsbmuxdClient _usbmuxd = new();
    private readonly WasapiAudioHost _audioHost = new();
    private readonly VigemGamepadHost _gamepadHost = new();
    private readonly GamepadWatchdog _gamepadWatchdog = new(ProtocolConstants.HeartbeatTimeout);
    private readonly SpeakerRestoreStateMachine _speakerRestore;
    private readonly CancellationTokenSource _cts = new();

    private readonly Channel<byte[]> _downlinkAudioChannel = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(6)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    private readonly Channel<BridgeMessage> _orderedControlChannel = Channel.CreateUnbounded<BridgeMessage>(
        new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

    private readonly object _stateGate = new();
    private AppSettings _settings;
    private TcpClient? _activeTcp;
    private BridgeProtocolSession? _activeSession;
    private int? _activeUsbDeviceId;
    private Task? _connectLoopTask;
    private Task? _watchdogTask;
    private Task? _audioSenderTask;
    private Task? _controlSenderTask;

    private string _connectionStatus = "Waiting for iPhone over Lightning USB...";
    private string _speakerStatus = "Normal PC speakers active";
    private string _activeRouteName = "—";
    private BluetoothProfileState _bluetoothProfile = BluetoothProfileState.Unknown;
    private AudioSessionCategoryState _sessionCategory = AudioSessionCategoryState.Unknown;
    private bool _audioSharingLikelyActive;
    private string _controllerName = "No controller";
    private byte _lastLargeRumble;
    private byte _lastSmallRumble;

    public BridgeCoordinatorService(AppSettings initialSettings)
    {
        _settings = CloneSettings(initialSettings);
        _speakerRestore = new SpeakerRestoreStateMachine(
            new PolicyConfigSwitcher(),
            new JsonFileRestoreStateStore());

        _audioHost.UpdateGains(_settings.GameGain, _settings.ChatGain, _settings.MasterGain);
        _audioHost.DownlinkFrameReady += OnDownlinkAudioFrameReady;
        _audioHost.WarningRaised += msg => LogRaised?.Invoke($"[Audio] {msg}");

        _gamepadHost.RumbleChanged += OnGamepadRumbleChanged;
        _usbmuxd.DeviceDetached += OnUsbDeviceDetached;
        _usbmuxd.StatusChanged += status =>
        {
            bool disconnected;
            lock (_stateGate)
            {
                disconnected = _activeSession is null;
                if (disconnected)
                    _connectionStatus = status;
            }
            if (disconnected)
                PublishTelemetry();
        };
    }

    public event Action<BridgeTelemetrySnapshot>? TelemetryChanged;
    public event Action<ControlSyncMessage>? RemoteControlSynced;
    public event Action<string>? LogRaised;

    public void Start()
    {
        var recovery = _speakerRestore.RecoverFromPriorCrash();
        if (recovery.Restored)
        {
            lock (_stateGate) _speakerStatus = recovery.Message;
            LogRaised?.Invoke($"[Speaker] {recovery.Message}");
        }

        _usbmuxd.StartWatching();
        _connectLoopTask = Task.Run(() => AutoConnectLoopAsync(_cts.Token));
        _watchdogTask = Task.Run(() => WatchdogLoopAsync(_cts.Token));
        _audioSenderTask = Task.Run(() => DownlinkAudioSendLoopAsync(_cts.Token));
        _controlSenderTask = Task.Run(() => OrderedControlSendLoopAsync(_cts.Token));
        PublishTelemetry();
    }

    public void UpdateSettings(AppSettings updated, bool restartAudioIfConnected, bool syncToPhone)
    {
        var snapshot = CloneSettings(updated);
        bool connected;
        bool prevAutoSwitch;
        string? prevMainId;

        lock (_stateGate)
        {
            prevAutoSwitch = _settings.AutoSwitchDefaultSpeakers;
            prevMainId = _settings.MainPlaybackDeviceId;
            _settings = snapshot;
            connected = _activeSession is { IsConnected: true };
        }

        _audioHost.UpdateGains(snapshot.GameGain, snapshot.ChatGain, snapshot.MasterGain);

        if (connected)
        {
            // Handle mid-session AutoSwitchDefaultSpeakers toggle & MainPlaybackDeviceId changes (I5).
            if (prevAutoSwitch && !snapshot.AutoSwitchDefaultSpeakers)
            {
                var restore = _speakerRestore.OnBridgeDisconnected();
                lock (_stateGate) _speakerStatus = restore.Message;
                LogRaised?.Invoke($"[Speaker] {restore.Message}");
                PublishTelemetry();
            }
            else if (snapshot.AutoSwitchDefaultSpeakers &&
                     (!prevAutoSwitch || !string.Equals(prevMainId, snapshot.MainPlaybackDeviceId, StringComparison.OrdinalIgnoreCase)))
            {
                var sw = _speakerRestore.OnBridgeConnected(snapshot.MainPlaybackDeviceId, true);
                lock (_stateGate) _speakerStatus = sw.Message;
                LogRaised?.Invoke($"[Speaker] {sw.Message}");
                PublishTelemetry();
            }

            if (restartAudioIfConnected)
            {
                _audioHost.Start(snapshot.MainPlaybackDeviceId, snapshot.ChatPlaybackDeviceId, snapshot.VirtualMicDeviceId);
            }

            if (syncToPhone)
            {
                EnqueueLocalControlSync(telemetryOnly: false);
            }
        }
    }

    public void EnsureSpeakersRestoredOnExit()
    {
        _gamepadHost.ResetToNeutral();
        _gamepadHost.Stop();
        _audioHost.Stop();
        var outcome = _speakerRestore.OnAppExit();
        if (outcome.Restored)
            LogRaised?.Invoke($"[Speaker] {outcome.Message}");
    }

    private void OnUsbDeviceDetached(int deviceId)
    {
        BridgeProtocolSession? sessionToDrop = null;
        lock (_stateGate)
        {
            if (_activeUsbDeviceId == deviceId && _activeSession is not null)
                sessionToDrop = _activeSession;
        }

        if (sessionToDrop is not null)
        {
            _ = HandleSessionDisconnectedAsync(sessionToDrop, "iPhone unplugged from USB");
        }
    }

    private async Task AutoConnectLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                BridgeProtocolSession? current;
                lock (_stateGate) current = _activeSession;
                if (current is { IsConnected: true })
                {
                    await Task.Delay(500, ct).ConfigureAwait(false);
                    continue;
                }

                var devices = _usbmuxd.AttachedUsbDevices;
                if (devices.Count == 0)
                {
                    await Task.Delay(750, ct).ConfigureAwait(false);
                    continue;
                }

                // Iterate all attached USB devices so a secondary charging iPad never starves the iPhone 13 (I6).
                bool connectedAny = false;
                string lastNotice = string.Empty;
                foreach (var target in devices)
                {
                    if (ct.IsCancellationRequested) break;

                    lock (_stateGate)
                        _connectionStatus = $"iPhone detected over USB ({ShortSerial(target.SerialNumber)}) — opening bridge...";
                    PublishTelemetry();

                    var attempt = await _usbmuxd.TryConnectToDeviceAsync(
                        target.DeviceId,
                        ProtocolConstants.DefaultBridgeTcpPort,
                        ct).ConfigureAwait(false);

                    if (attempt.Succeeded)
                    {
                        await AttachSessionAsync(target.DeviceId, attempt.Client!, attempt.Stream!).ConfigureAwait(false);
                        connectedAny = true;
                        break;
                    }

                    lastNotice = $"USB device {ShortSerial(target.SerialNumber)}: {attempt.ErrorMessage ?? "not ready"}";
                }

                if (!connectedAny)
                {
                    lock (_stateGate) _connectionStatus = lastNotice;
                    PublishTelemetry();
                    await Task.Delay(1000, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                LogRaised?.Invoke($"[USB] Reconnect loop error: {ex.Message}");
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
        }
    }

    private Task AttachSessionAsync(int usbDeviceId, TcpClient tcp, NetworkStream stream)
    {
        var session = new BridgeProtocolSession(stream, EndpointRole.WindowsHost);
        AppSettings cfg;
        lock (_stateGate)
        {
            _activeTcp = tcp;
            _activeSession = session;
            _activeUsbDeviceId = usbDeviceId;
            cfg = CloneSettings(_settings);
        }

        // Flush any stale audio frames left from a previous session.
        while (_downlinkAudioChannel.Reader.TryRead(out _)) { }

        var switchOutcome = _speakerRestore.OnBridgeConnected(cfg.MainPlaybackDeviceId, cfg.AutoSwitchDefaultSpeakers);
        lock (_stateGate) _speakerStatus = switchOutcome.Message;
        LogRaised?.Invoke($"[Speaker] {switchOutcome.Message}");

        if (_gamepadHost.TryStart())
            LogRaised?.Invoke("[Gamepad] Virtual Xbox 360 controller connected via ViGEmBus.");
        else
            LogRaised?.Invoke($"[Gamepad] {_gamepadHost.StatusMessage}");

        _audioHost.UpdateGains(cfg.GameGain, cfg.ChatGain, cfg.MasterGain);
        _audioHost.Start(cfg.MainPlaybackDeviceId, cfg.ChatPlaybackDeviceId, cfg.VirtualMicDeviceId);

        session.MessageReceived += OnSessionMessageReceived;
        session.Disconnected += reason => _ = HandleSessionDisconnectedAsync(session, reason);

        lock (_stateGate) _connectionStatus = "Connected to iPhone 13 over Lightning USB";
        session.Start();

        // Windows is authoritative for persisted mix/mic settings on connect (C5).
        EnqueueLocalControlSync(telemetryOnly: false);
        PublishTelemetry();
        return Task.CompletedTask;
    }

    private async Task HandleSessionDisconnectedAsync(BridgeProtocolSession session, string reason)
    {
        TcpClient? tcpToClose = null;
        lock (_stateGate)
        {
            if (!ReferenceEquals(_activeSession, session))
                return;
            _activeSession = null;
            _activeUsbDeviceId = null;
            tcpToClose = _activeTcp;
            _activeTcp = null;
        }

        LogRaised?.Invoke($"[USB] Disconnected: {reason}");

        var neutral = _gamepadWatchdog.ForceNeutral();
        _gamepadHost.ApplyState(neutral);
        _gamepadHost.Stop();
        _audioHost.Stop();

        var restoreOutcome = _speakerRestore.OnBridgeDisconnected();
        lock (_stateGate)
        {
            _speakerStatus = restoreOutcome.Message;
            _connectionStatus = $"Disconnected ({reason}) — waiting for iPhone...";
            _activeRouteName = "—";
            _bluetoothProfile = BluetoothProfileState.Unknown;
            _sessionCategory = AudioSessionCategoryState.Unknown;
            _audioSharingLikelyActive = false;
            _controllerName = "No controller";
            _lastLargeRumble = 0;
            _lastSmallRumble = 0;
        }
        LogRaised?.Invoke($"[Speaker] {restoreOutcome.Message}");

        try { await session.DisposeAsync().ConfigureAwait(false); } catch { }
        try { tcpToClose?.Dispose(); } catch { }

        PublishTelemetry();
    }

    private void OnSessionMessageReceived(BridgeMessage message)
    {
        var now = DateTimeOffset.UtcNow;
        switch (message)
        {
            case HelloMessage hello:
                if (hello.SampleRate != ProtocolConstants.DefaultSampleRate ||
                    hello.DownChannels != ProtocolConstants.DefaultDownChannels ||
                    hello.BitsPerSample != ProtocolConstants.DefaultBitsPerSample)
                {
                    LogRaised?.Invoke($"[Protocol] Warning: peer HELLO format mismatch ({hello.SampleRate}Hz/{hello.DownChannels}ch/{hello.BitsPerSample}bit).");
                }
                break;

            case HeartbeatMessage:
                _gamepadWatchdog.OnHeartbeat(now);
                break;

            case AudioUpMessage audioUp:
                _audioHost.PushIncomingMicAudio(audioUp.PcmBytes);
                break;

            case GamepadStateMessage gp:
                _gamepadWatchdog.OnGamepadPacket(gp, now);
                _gamepadHost.ApplyState(gp);
                break;

            case ControlSyncMessage sync:
                bool applyControls = !sync.TelemetryOnly;
                lock (_stateGate)
                {
                    if (applyControls)
                    {
                        _settings.MicMode = sync.MicMode;
                        _settings.MicMuted = sync.MicMuted;
                        _settings.GameGain = sync.GameGain;
                        _settings.ChatGain = sync.ChatGain;
                        _settings.MasterGain = sync.MasterGain;
                    }
                    _activeRouteName = string.IsNullOrWhiteSpace(sync.RouteName) ? "—" : sync.RouteName;
                    _bluetoothProfile = sync.BluetoothProfile;
                    _sessionCategory = sync.SessionCategory;
                    _audioSharingLikelyActive = sync.AudioSharingLikelyActive;
                    _controllerName = string.IsNullOrWhiteSpace(sync.ControllerName) ? "No controller" : sync.ControllerName;
                }

                if (applyControls)
                {
                    _audioHost.UpdateGains(sync.GameGain, sync.ChatGain, sync.MasterGain);
                    RemoteControlSynced?.Invoke(sync);
                }

                PublishTelemetry();
                break;
        }
    }

    private void OnDownlinkAudioFrameReady(byte[] pcmBytes)
    {
        // Enqueue non-blocking into bounded 6-frame Channel (never blocks 5 ms clock, never drops on brief lock contention).
        _downlinkAudioChannel.Writer.TryWrite(pcmBytes);
    }

    private async Task DownlinkAudioSendLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var pcmBytes in _downlinkAudioChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                BridgeProtocolSession? session;
                lock (_stateGate) session = _activeSession;
                if (session is { IsConnected: true })
                {
                    await session.SendAsync(new AudioDownMessage(pcmBytes), ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task OrderedControlSendLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var msg in _orderedControlChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                BridgeProtocolSession? session;
                lock (_stateGate) session = _activeSession;
                if (session is { IsConnected: true })
                {
                    await session.SendAsync(msg, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void OnGamepadRumbleChanged(RumbleStateMessage rumble)
    {
        lock (_stateGate)
        {
            _lastLargeRumble = rumble.LargeMotor;
            _lastSmallRumble = rumble.SmallMotor;
        }
        PublishTelemetry();
        _orderedControlChannel.Writer.TryWrite(rumble);
    }

    private void EnqueueLocalControlSync(bool telemetryOnly)
    {
        ControlSyncMessage msg;
        lock (_stateGate)
        {
            msg = new ControlSyncMessage(
                _settings.MicMode,
                _settings.GameGain,
                _settings.ChatGain,
                _settings.MasterGain,
                _settings.MicMuted,
                _audioSharingLikelyActive,
                _sessionCategory,
                _bluetoothProfile,
                _activeRouteName == "—" ? string.Empty : _activeRouteName,
                _controllerName == "No controller" ? string.Empty : _controllerName,
                TelemetryOnly: telemetryOnly);
        }

        _orderedControlChannel.Writer.TryWrite(msg);
    }

    private async Task WatchdogLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (_gamepadWatchdog.CheckTimeout(DateTimeOffset.UtcNow, out var neutral))
                {
                    _gamepadHost.ApplyState(neutral);
                    LogRaised?.Invoke("[Gamepad] 1.5 s inactivity timeout — neutralized virtual Xbox controller.");
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void PublishTelemetry()
    {
        BridgeTelemetrySnapshot snapshot;
        lock (_stateGate)
        {
            snapshot = new BridgeTelemetrySnapshot(
                _activeSession is { IsConnected: true },
                _connectionStatus,
                _speakerStatus,
                _gamepadHost.StatusMessage,
                _activeRouteName,
                _bluetoothProfile,
                _sessionCategory,
                _audioSharingLikelyActive,
                _controllerName,
                _lastLargeRumble,
                _lastSmallRumble);
        }

        TelemetryChanged?.Invoke(snapshot);
    }

    private static AppSettings CloneSettings(AppSettings s) => new()
    {
        MainPlaybackDeviceId = s.MainPlaybackDeviceId,
        ChatPlaybackDeviceId = s.ChatPlaybackDeviceId,
        VirtualMicDeviceId = s.VirtualMicDeviceId,
        AutoSwitchDefaultSpeakers = s.AutoSwitchDefaultSpeakers,
        MicMode = s.MicMode,
        MicMuted = s.MicMuted,
        GameGain = s.GameGain,
        ChatGain = s.ChatGain,
        MasterGain = s.MasterGain
    };

    private static string ShortSerial(string serial) =>
        serial.Length > 10 ? serial[..6] + "…" + serial[^4..] : serial;

    public async ValueTask DisposeAsync()
    {
        try { _cts.Cancel(); } catch { }
        _downlinkAudioChannel.Writer.TryComplete();
        _orderedControlChannel.Writer.TryComplete();

        BridgeProtocolSession? active;
        lock (_stateGate) active = _activeSession;
        if (active is not null)
        {
            await HandleSessionDisconnectedAsync(active, "Application exiting").ConfigureAwait(false);
        }

        EnsureSpeakersRestoredOnExit();
        await _usbmuxd.DisposeAsync().ConfigureAwait(false);

        foreach (var task in new[] { _connectLoopTask, _watchdogTask, _audioSenderTask, _controlSenderTask })
        {
            if (task is not null)
            {
                try { await task.ConfigureAwait(false); } catch { }
            }
        }

        _audioHost.Dispose();
        _gamepadHost.Dispose();
        _cts.Dispose();
    }
}
