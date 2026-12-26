using System.Net.Sockets;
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
/// usbmuxd auto-connect -> crash-safe speaker switch -> WASAPI ChatMix & Virtual Mic
/// -> ViGEmBus virtual Xbox 360 + rumble -> 1.5 s watchdog -> speaker restore on disconnect/exit.
/// </summary>
public sealed class BridgeCoordinatorService : IAsyncDisposable
{
    private readonly UsbmuxdClient _usbmuxd = new();
    private readonly WasapiAudioHost _audioHost = new();
    private readonly VigemGamepadHost _gamepadHost = new();
    private readonly GamepadWatchdog _gamepadWatchdog = new(ProtocolConstants.HeartbeatTimeout);
    private readonly SpeakerRestoreStateMachine _speakerRestore;
    private readonly CancellationTokenSource _cts = new();

    private readonly object _stateGate = new();
    private AppSettings _settings;
    private TcpClient? _activeTcp;
    private BridgeProtocolSession? _activeSession;
    private Task? _connectLoopTask;
    private Task? _watchdogTask;

    private string _connectionStatus = "Waiting for iPhone over Lightning USB...";
    private string _speakerStatus = "Normal PC speakers active";
    private string _activeRouteName = "—";
    private BluetoothProfileState _bluetoothProfile = BluetoothProfileState.Unknown;
    private AudioSessionCategoryState _sessionCategory = AudioSessionCategoryState.Unknown;
    private bool _audioSharingLikelyActive;
    private string _controllerName = "No controller";
    private byte _lastLargeRumble;
    private byte _lastSmallRumble;
    private int _isDownlinkSending;

    public BridgeCoordinatorService(AppSettings initialSettings)
    {
        _settings = initialSettings;
        _speakerRestore = new SpeakerRestoreStateMachine(
            new PolicyConfigSwitcher(),
            new JsonFileRestoreStateStore());

        _audioHost.UpdateGains(_settings.GameGain, _settings.ChatGain, _settings.MasterGain);
        _audioHost.DownlinkFrameReady += OnDownlinkAudioFrameReady;
        _audioHost.WarningRaised += msg => LogRaised?.Invoke($"[Audio] {msg}");

        _gamepadHost.RumbleChanged += OnGamepadRumbleChanged;
        _usbmuxd.StatusChanged += status =>
        {
            if (_activeSession is null)
            {
                _connectionStatus = status;
                PublishTelemetry();
            }
        };
    }

    public event Action<BridgeTelemetrySnapshot>? TelemetryChanged;
    public event Action<ControlSyncMessage>? RemoteControlSynced;
    public event Action<string>? LogRaised;

    public void Start()
    {
        // Crash-safe startup recovery (Decision 2A): restore speakers if prior process crashed mid-session.
        var recovery = _speakerRestore.RecoverFromPriorCrash();
        if (recovery.Restored)
        {
            _speakerStatus = recovery.Message;
            LogRaised?.Invoke($"[Speaker] {recovery.Message}");
        }

        _usbmuxd.StartWatching();
        _connectLoopTask = Task.Run(() => AutoConnectLoopAsync(_cts.Token));
        _watchdogTask = Task.Run(() => WatchdogLoopAsync(_cts.Token));
        PublishTelemetry();
    }

    public void UpdateSettings(AppSettings updated, bool restartAudioIfConnected, bool syncToPhone)
    {
        bool connected;
        lock (_stateGate)
        {
            _settings = updated;
            connected = _activeSession is { IsConnected: true };
        }

        _audioHost.UpdateGains(updated.GameGain, updated.ChatGain, updated.MasterGain);

        if (connected && restartAudioIfConnected)
        {
            _audioHost.Start(updated.MainPlaybackDeviceId, updated.ChatPlaybackDeviceId, updated.VirtualMicDeviceId);
        }

        if (connected && syncToPhone)
        {
            _ = SendLocalControlSyncAsync();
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

    private async Task AutoConnectLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_activeSession is { IsConnected: true })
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

                var target = devices.First();
                _connectionStatus = $"iPhone detected over USB ({ShortSerial(target.SerialNumber)}) — opening bridge...";
                PublishTelemetry();

                var conn = await _usbmuxd.TryConnectToDeviceAsync(
                    target.DeviceId,
                    ProtocolConstants.DefaultBridgeTcpPort,
                    ct).ConfigureAwait(false);

                if (conn is null)
                {
                    _connectionStatus = $"iPhone plugged in ({ShortSerial(target.SerialNumber)}) — open Hearing Aids app on iPhone.";
                    PublishTelemetry();
                    await Task.Delay(1000, ct).ConfigureAwait(false);
                    continue;
                }

                await AttachSessionAsync(conn.Value.Client, conn.Value.Stream).ConfigureAwait(false);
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

    private async Task AttachSessionAsync(TcpClient tcp, NetworkStream stream)
    {
        var session = new BridgeProtocolSession(stream, EndpointRole.WindowsHost);
        AppSettings cfg;
        lock (_stateGate)
        {
            _activeTcp = tcp;
            _activeSession = session;
            cfg = _settings;
        }

        var switchOutcome = _speakerRestore.OnBridgeConnected(cfg.MainPlaybackDeviceId, cfg.AutoSwitchDefaultSpeakers);
        _speakerStatus = switchOutcome.Message;
        LogRaised?.Invoke($"[Speaker] {switchOutcome.Message}");

        if (_gamepadHost.TryStart())
            LogRaised?.Invoke("[Gamepad] Virtual Xbox 360 controller connected via ViGEmBus.");
        else
            LogRaised?.Invoke($"[Gamepad] {_gamepadHost.StatusMessage}");

        _audioHost.UpdateGains(cfg.GameGain, cfg.ChatGain, cfg.MasterGain);
        _audioHost.Start(cfg.MainPlaybackDeviceId, cfg.ChatPlaybackDeviceId, cfg.VirtualMicDeviceId);

        session.MessageReceived += OnSessionMessageReceived;
        session.Disconnected += reason => _ = HandleSessionDisconnectedAsync(session, reason);

        _connectionStatus = "Connected to iPhone 13 over Lightning USB";
        session.Start();
        await SendLocalControlSyncAsync().ConfigureAwait(false);
        PublishTelemetry();
    }

    private async Task HandleSessionDisconnectedAsync(BridgeProtocolSession session, string reason)
    {
        TcpClient? tcpToClose = null;
        lock (_stateGate)
        {
            if (!ReferenceEquals(_activeSession, session))
                return;
            _activeSession = null;
            tcpToClose = _activeTcp;
            _activeTcp = null;
        }

        LogRaised?.Invoke($"[USB] Disconnected: {reason}");

        // Immediately zero controller inputs & stop virtual gamepad so nothing sticks.
        var neutral = _gamepadWatchdog.ForceNeutral();
        _gamepadHost.ApplyState(neutral);
        _gamepadHost.Stop();

        _audioHost.Stop();

        var restoreOutcome = _speakerRestore.OnBridgeDisconnected();
        _speakerStatus = restoreOutcome.Message;
        LogRaised?.Invoke($"[Speaker] {restoreOutcome.Message}");

        _connectionStatus = $"Disconnected ({reason}) — waiting for iPhone...";
        _activeRouteName = "—";
        _bluetoothProfile = BluetoothProfileState.Unknown;
        _sessionCategory = AudioSessionCategoryState.Unknown;
        _audioSharingLikelyActive = false;
        _controllerName = "No controller";
        _lastLargeRumble = 0;
        _lastSmallRumble = 0;

        try { await session.DisposeAsync().ConfigureAwait(false); } catch { }
        try { tcpToClose?.Dispose(); } catch { }

        PublishTelemetry();
    }

    private void OnSessionMessageReceived(BridgeMessage message)
    {
        var now = DateTimeOffset.UtcNow;
        switch (message)
        {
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
                lock (_stateGate)
                {
                    _settings.MicMode = sync.MicMode;
                    _settings.MicMuted = sync.MicMuted;
                    _settings.GameGain = sync.GameGain;
                    _settings.ChatGain = sync.ChatGain;
                    _settings.MasterGain = sync.MasterGain;
                    _activeRouteName = string.IsNullOrWhiteSpace(sync.RouteName) ? "—" : sync.RouteName;
                    _bluetoothProfile = sync.BluetoothProfile;
                    _sessionCategory = sync.SessionCategory;
                    _audioSharingLikelyActive = sync.AudioSharingLikelyActive;
                    _controllerName = string.IsNullOrWhiteSpace(sync.ControllerName) ? "No controller" : sync.ControllerName;
                }
                _audioHost.UpdateGains(sync.GameGain, sync.ChatGain, sync.MasterGain);
                RemoteControlSynced?.Invoke(sync);
                PublishTelemetry();
                break;
        }
    }

    private void OnDownlinkAudioFrameReady(byte[] pcmBytes)
    {
        var session = _activeSession;
        if (session is null || !session.IsConnected) return;

        // Non-blocking drop if TCP write queue is congested to prevent unbounded Task buildup.
        if (Interlocked.CompareExchange(ref _isDownlinkSending, 1, 0) != 0)
            return;

        _ = SendDownlinkFrameAsync(session, pcmBytes);
    }

    private async Task SendDownlinkFrameAsync(BridgeProtocolSession session, byte[] pcmBytes)
    {
        try
        {
            await session.SendAsync(new AudioDownMessage(pcmBytes)).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _isDownlinkSending, 0);
        }
    }

    private void OnGamepadRumbleChanged(RumbleStateMessage rumble)
    {
        _lastLargeRumble = rumble.LargeMotor;
        _lastSmallRumble = rumble.SmallMotor;
        PublishTelemetry();

        var session = _activeSession;
        if (session is { IsConnected: true })
            _ = session.SendAsync(rumble);
    }

    private async Task SendLocalControlSyncAsync()
    {
        BridgeProtocolSession? session;
        ControlSyncMessage msg;
        lock (_stateGate)
        {
            session = _activeSession;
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
                _controllerName == "No controller" ? string.Empty : _controllerName);
        }

        if (session is { IsConnected: true })
            await session.SendAsync(msg).ConfigureAwait(false);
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
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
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

    private static string ShortSerial(string serial) =>
        serial.Length > 10 ? serial[..6] + "…" + serial[^4..] : serial;

    public async ValueTask DisposeAsync()
    {
        try { _cts.Cancel(); } catch { }
        if (_activeSession is not null)
        {
            await HandleSessionDisconnectedAsync(_activeSession, "Application exiting").ConfigureAwait(false);
        }

        EnsureSpeakersRestoredOnExit();
        await _usbmuxd.DisposeAsync().ConfigureAwait(false);

        if (_connectLoopTask is not null)
        {
            try { await _connectLoopTask.ConfigureAwait(false); } catch { }
        }
        if (_watchdogTask is not null)
        {
            try { await _watchdogTask.ConfigureAwait(false); } catch { }
        }

        _audioHost.Dispose();
        _gamepadHost.Dispose();
        _cts.Dispose();
    }
}
