using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using HearingAids.Core.Protocol;
using HearingAids.Windows.Services;

namespace HearingAids.Windows.ViewModels;

public sealed record MicModeChoice(MicMode Mode, string Label);

public sealed class MainViewModel : INotifyPropertyChanged, IAsyncDisposable
{
    private static readonly AudioDeviceOption NoneDevice = new(string.Empty, "None (Single-Channel Mode)", false);

    private readonly AppSettings _settings;
    private readonly BridgeCoordinatorService _coordinator;
    private bool _suppressRemoteEcho;
    private bool _isRefreshingDevices;

    private bool _isConnected;
    private string _connectionStatus = "Starting...";
    private string _speakerStatus = "Normal PC speakers active";
    private string _gamepadStatus = "Waiting for connection";
    private string _activeRouteText = "—";
    private string _sessionCategoryText = "—";
    private string _controllerText = "No controller";
    private string _rumbleText = "Idle (0 / 0)";
    private string _micPolicyBanner = string.Empty;

    private AudioDeviceOption? _selectedMainDevice;
    private AudioDeviceOption? _selectedChatDevice;
    private AudioDeviceOption? _selectedVirtualMicDevice;

    public MainViewModel()
    {
        _settings = SettingsStore.Load();
        _coordinator = new BridgeCoordinatorService(_settings);
        _coordinator.TelemetryChanged += OnTelemetryChanged;
        _coordinator.RemoteControlSynced += OnRemoteControlSynced;
        _coordinator.LogRaised += AppendLog;

        MicModes = new[]
        {
            new MicModeChoice(MicMode.IPhoneMic, "iPhone Mic (Stereo A2DP Audio)"),
            new MicModeChoice(MicMode.HeadphoneHfp, "Headphone Mic (HFP — Mono Call Quality)"),
            new MicModeChoice(MicMode.Off, "Off — Use PC Mic (Full Audio Sharing)")
        };

        RefreshAudioDevices();
        UpdateMicPolicyBanner();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<AudioDeviceOption> MainDevices { get; } = new();
    public ObservableCollection<AudioDeviceOption> ChatDevices { get; } = new();
    public ObservableCollection<AudioDeviceOption> VirtualMicDevices { get; } = new();
    public ObservableCollection<DiagnosticCheckItem> Diagnostics { get; } = new();
    public ObservableCollection<string> EventLog { get; } = new();
    public IReadOnlyList<MicModeChoice> MicModes { get; }

    public bool IsConnected { get => _isConnected; private set => SetField(ref _isConnected, value); }
    public string ConnectionStatus { get => _connectionStatus; private set => SetField(ref _connectionStatus, value); }
    public string SpeakerStatus { get => _speakerStatus; private set => SetField(ref _speakerStatus, value); }
    public string GamepadStatus { get => _gamepadStatus; private set => SetField(ref _gamepadStatus, value); }
    public string ActiveRouteText { get => _activeRouteText; private set => SetField(ref _activeRouteText, value); }
    public string SessionCategoryText { get => _sessionCategoryText; private set => SetField(ref _sessionCategoryText, value); }
    public string ControllerText { get => _controllerText; private set => SetField(ref _controllerText, value); }
    public string RumbleText { get => _rumbleText; private set => SetField(ref _rumbleText, value); }
    public string MicPolicyBanner { get => _micPolicyBanner; private set => SetField(ref _micPolicyBanner, value); }

    public AudioDeviceOption? SelectedMainDevice
    {
        get => _selectedMainDevice;
        set
        {
            if (SetField(ref _selectedMainDevice, value) && !_isRefreshingDevices)
            {
                _settings.MainPlaybackDeviceId = value?.Id;
                PersistAndApply(restartAudio: true, syncToPhone: false);
            }
        }
    }

    public AudioDeviceOption? SelectedChatDevice
    {
        get => _selectedChatDevice;
        set
        {
            if (SetField(ref _selectedChatDevice, value) && !_isRefreshingDevices)
            {
                _settings.ChatPlaybackDeviceId = string.IsNullOrEmpty(value?.Id) ? null : value.Id;
                PersistAndApply(restartAudio: true, syncToPhone: false);
            }
        }
    }

    public AudioDeviceOption? SelectedVirtualMicDevice
    {
        get => _selectedVirtualMicDevice;
        set
        {
            if (SetField(ref _selectedVirtualMicDevice, value) && !_isRefreshingDevices)
            {
                _settings.VirtualMicDeviceId = string.IsNullOrEmpty(value?.Id) ? null : value.Id;
                PersistAndApply(restartAudio: true, syncToPhone: false);
            }
        }
    }

    public bool AutoSwitchDefaultSpeakers
    {
        get => _settings.AutoSwitchDefaultSpeakers;
        set
        {
            if (_settings.AutoSwitchDefaultSpeakers != value)
            {
                _settings.AutoSwitchDefaultSpeakers = value;
                OnPropertyChanged();
                PersistAndApply(restartAudio: false, syncToPhone: false);
            }
        }
    }

    public MicMode SelectedMicMode
    {
        get => _settings.MicMode;
        set
        {
            if (_settings.MicMode != value)
            {
                _settings.MicMode = value;
                OnPropertyChanged();
                UpdateMicPolicyBanner();
                PersistAndApply(restartAudio: false, syncToPhone: !_suppressRemoteEcho);
            }
        }
    }

    public bool MicMuted
    {
        get => _settings.MicMuted;
        set
        {
            if (_settings.MicMuted != value)
            {
                _settings.MicMuted = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(MicMuteButtonText));
                UpdateMicPolicyBanner();
                PersistAndApply(restartAudio: false, syncToPhone: !_suppressRemoteEcho);
            }
        }
    }

    public string MicMuteButtonText => MicMuted ? "Mic Muted (Pure .playback)" : "Mute Mic";

    public int GameGain
    {
        get => _settings.GameGain;
        set
        {
            byte clamped = (byte)Math.Clamp(value, 0, 100);
            if (_settings.GameGain != clamped)
            {
                _settings.GameGain = clamped;
                OnPropertyChanged();
                PersistAndApply(restartAudio: false, syncToPhone: !_suppressRemoteEcho);
            }
        }
    }

    public int ChatGain
    {
        get => _settings.ChatGain;
        set
        {
            byte clamped = (byte)Math.Clamp(value, 0, 100);
            if (_settings.ChatGain != clamped)
            {
                _settings.ChatGain = clamped;
                OnPropertyChanged();
                PersistAndApply(restartAudio: false, syncToPhone: !_suppressRemoteEcho);
            }
        }
    }

    public int MasterGain
    {
        get => _settings.MasterGain;
        set
        {
            byte clamped = (byte)Math.Clamp(value, 0, 100);
            if (_settings.MasterGain != clamped)
            {
                _settings.MasterGain = clamped;
                OnPropertyChanged();
                PersistAndApply(restartAudio: false, syncToPhone: !_suppressRemoteEcho);
            }
        }
    }

    public async Task InitializeAsync()
    {
        _coordinator.Start();
        await RefreshDiagnosticsAsync();
    }

    public void RefreshAudioDevices()
    {
        var devices = WasapiAudioHost.EnumeratePlaybackDevices();
        string? prevMain = _settings.MainPlaybackDeviceId;
        string? prevChat = _settings.ChatPlaybackDeviceId;
        string? prevMic = _settings.VirtualMicDeviceId;

        _isRefreshingDevices = true;
        try
        {
            MainDevices.Clear();
            ChatDevices.Clear();
            VirtualMicDevices.Clear();

            ChatDevices.Add(NoneDevice);
            VirtualMicDevices.Add(new AudioDeviceOption(string.Empty, "None (Disable Virtual Mic)", false));

            foreach (var d in devices)
            {
                MainDevices.Add(d);
                ChatDevices.Add(d);
                VirtualMicDevices.Add(d);
            }

            _selectedMainDevice = MainDevices.FirstOrDefault(d => d.Id == prevMain)
                ?? MainDevices.FirstOrDefault(d => d.IsVirtualHint)
                ?? MainDevices.FirstOrDefault();

            _selectedChatDevice = ChatDevices.FirstOrDefault(d => d.Id == (prevChat ?? string.Empty))
                ?? NoneDevice;

            _selectedVirtualMicDevice = VirtualMicDevices.FirstOrDefault(d => d.Id == (prevMic ?? string.Empty))
                ?? VirtualMicDevices.FirstOrDefault(d => d.IsVirtualHint && d.Id != _selectedMainDevice?.Id)
                ?? VirtualMicDevices.FirstOrDefault();

            _settings.MainPlaybackDeviceId = _selectedMainDevice?.Id;
            _settings.ChatPlaybackDeviceId = string.IsNullOrEmpty(_selectedChatDevice?.Id) ? null : _selectedChatDevice.Id;
            _settings.VirtualMicDeviceId = string.IsNullOrEmpty(_selectedVirtualMicDevice?.Id) ? null : _selectedVirtualMicDevice.Id;

            OnPropertyChanged(nameof(SelectedMainDevice));
            OnPropertyChanged(nameof(SelectedChatDevice));
            OnPropertyChanged(nameof(SelectedVirtualMicDevice));
        }
        finally
        {
            _isRefreshingDevices = false;
        }

        bool changed = !string.Equals(prevMain, _settings.MainPlaybackDeviceId, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(prevChat, _settings.ChatPlaybackDeviceId, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(prevMic, _settings.VirtualMicDeviceId, StringComparison.OrdinalIgnoreCase);

        if (changed)
        {
            PersistAndApply(restartAudio: true, syncToPhone: false);
        }
    }

    public async Task RefreshDiagnosticsAsync()
    {
        var checks = await SetupDiagnostics.RunChecksAsync();
        RunOnUi(() =>
        {
            Diagnostics.Clear();
            foreach (var c in checks)
                Diagnostics.Add(c);
        });
    }

    public void ToggleMicMute() => MicMuted = !MicMuted;

    public void EnsureSpeakersRestoredOnExit() => _coordinator.EnsureSpeakersRestoredOnExit();

    private void OnTelemetryChanged(BridgeTelemetrySnapshot snap)
    {
        RunOnUi(() =>
        {
            IsConnected = snap.IsConnected;
            ConnectionStatus = snap.ConnectionStatus;
            SpeakerStatus = snap.SpeakerStatus;
            GamepadStatus = snap.GamepadStatus;
            ActiveRouteText = $"{snap.ActiveRouteName} ({snap.BluetoothProfile})";
            SessionCategoryText = snap.SessionCategory switch
            {
                AudioSessionCategoryState.Playback => ".playback (Audio Sharing & Spatial Ready)",
                AudioSessionCategoryState.PlayAndRecord => ".playAndRecord (Mic Active)",
                _ => "—"
            };
            ControllerText = snap.ControllerName;
            RumbleText = snap.LastLargeRumble == 0 && snap.LastSmallRumble == 0
                ? "Idle (0 / 0)"
                : $"Active (L:{snap.LastLargeRumble} / R:{snap.LastSmallRumble})";
        });
    }

    private void OnRemoteControlSynced(ControlSyncMessage sync)
    {
        if (sync.TelemetryOnly) return;
        RunOnUi(() =>
        {
            _suppressRemoteEcho = true;
            try
            {
                SelectedMicMode = sync.MicMode;
                MicMuted = sync.MicMuted;
                GameGain = sync.GameGain;
                ChatGain = sync.ChatGain;
                MasterGain = sync.MasterGain;
            }
            finally
            {
                _suppressRemoteEcho = false;
            }
        });
    }

    private void UpdateMicPolicyBanner()
    {
        if (SelectedMicMode == MicMode.Off || MicMuted)
        {
            MicPolicyBanner = "Pure .playback mode active on iPhone — AirPods Pro 2 + Beats Studio 3 Audio Sharing & Spatial Audio fully unlocked.";
        }
        else if (SelectedMicMode == MicMode.IPhoneMic)
        {
            MicPolicyBanner = "Stereo A2DP locked + iPhone 13 built-in mic active. Tip: tap Mute Mic or set Mic Off if you want simultaneous iOS Audio Sharing.";
        }
        else
        {
            MicPolicyBanner = "WARNING: Headphone Mic (HFP) forces Bluetooth headphones into mono call quality. Switch back to iPhone Mic for stereo game audio.";
        }
    }

    private void PersistAndApply(bool restartAudio, bool syncToPhone)
    {
        SettingsStore.Save(_settings);
        _coordinator.UpdateSettings(_settings, restartAudio, syncToPhone);
    }

    private void AppendLog(string message)
    {
        RunOnUi(() =>
        {
            EventLog.Insert(0, $"{DateTime.Now:HH:mm:ss}  {message}");
            while (EventLog.Count > 80)
                EventLog.RemoveAt(EventLog.Count - 1);
        });
    }

    private static void RunOnUi(Action action)
    {
        var app = System.Windows.Application.Current;
        if (app is null || app.Dispatcher.CheckAccess())
            action();
        else
            app.Dispatcher.BeginInvoke(action);
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public ValueTask DisposeAsync() => _coordinator.DisposeAsync();
}
