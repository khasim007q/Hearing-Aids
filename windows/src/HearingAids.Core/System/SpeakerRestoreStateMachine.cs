using System.Text.Json;

namespace HearingAids.Core.AudioRouting;

public interface IDefaultAudioDeviceController
{
    string? GetDefaultPlaybackDeviceId();
    bool TrySetDefaultPlaybackDevice(string deviceId);
}

public sealed record SpeakerRestoreRecord(
    string OriginalDeviceId,
    string VirtualDeviceId,
    DateTimeOffset SwitchedAtUtc);

public interface IRestoreStateStore
{
    SpeakerRestoreRecord? Load();
    void Save(SpeakerRestoreRecord record);
    void Clear();
}

public readonly record struct SpeakerSwitchOutcome(bool Switched, string Message);
public readonly record struct SpeakerRestoreOutcome(bool Restored, string Message);

/// <summary>
/// Crash-safe Windows default playback switcher & restorer (Decision 2A).
/// Persists the prior physical speaker device ID before switching to the Main/Game virtual
/// audio endpoint, preventing accidental overwrite on rapid reconnects and restoring cleanly
/// on disconnect, app exit, or post-crash startup recovery.
/// </summary>
public sealed class SpeakerRestoreStateMachine
{
    private readonly IDefaultAudioDeviceController _devices;
    private readonly IRestoreStateStore _store;
    private readonly object _gate = new();

    public SpeakerRestoreStateMachine(IDefaultAudioDeviceController devices, IRestoreStateStore store)
    {
        _devices = devices ?? throw new ArgumentNullException(nameof(devices));
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public SpeakerRestoreOutcome RecoverFromPriorCrash()
    {
        lock (_gate)
        {
            return RestoreLocked("Crash recovery");
        }
    }

    public SpeakerSwitchOutcome OnBridgeConnected(string? virtualMainDeviceId, bool autoSwitchEnabled)
    {
        lock (_gate)
        {
            if (!autoSwitchEnabled)
                return new SpeakerSwitchOutcome(false, "Auto-switch disabled by user.");

            if (string.IsNullOrWhiteSpace(virtualMainDeviceId))
                return new SpeakerSwitchOutcome(false, "No Main/Game virtual audio endpoint configured.");

            var existing = _store.Load();
            string? currentDefault = _devices.GetDefaultPlaybackDeviceId();

            // Preserve original physical speaker across duplicate/rapid reconnects.
            string? originalToKeep = existing?.OriginalDeviceId;
            if (string.IsNullOrWhiteSpace(originalToKeep))
            {
                if (string.IsNullOrWhiteSpace(currentDefault) ||
                    string.Equals(currentDefault, virtualMainDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    return new SpeakerSwitchOutcome(false, "Windows default playback is already on the configured virtual endpoint.");
                }

                originalToKeep = currentDefault;
            }

            var record = new SpeakerRestoreRecord(originalToKeep, virtualMainDeviceId, DateTimeOffset.UtcNow);
            _store.Save(record);

            if (string.Equals(currentDefault, virtualMainDeviceId, StringComparison.OrdinalIgnoreCase))
                return new SpeakerSwitchOutcome(true, "Already switched to virtual endpoint; original speaker preserved.");

            if (!_devices.TrySetDefaultPlaybackDevice(virtualMainDeviceId))
            {
                // Revert persisted state if we never actually switched away from original.
                if (existing is null)
                    _store.Clear();
                return new SpeakerSwitchOutcome(false, "Failed to switch Windows default playback to configured virtual endpoint.");
            }

            return new SpeakerSwitchOutcome(true, "Switched Windows default playback to virtual endpoint.");
        }
    }

    public SpeakerRestoreOutcome OnBridgeDisconnected()
    {
        lock (_gate)
        {
            return RestoreLocked("Disconnect");
        }
    }

    public SpeakerRestoreOutcome OnAppExit()
    {
        lock (_gate)
        {
            return RestoreLocked("App exit");
        }
    }

    private SpeakerRestoreOutcome RestoreLocked(string reason)
    {
        var record = _store.Load();
        if (record is null || string.IsNullOrWhiteSpace(record.OriginalDeviceId))
            return new SpeakerRestoreOutcome(false, $"{reason}: no prior speaker restore pending.");

        try
        {
            bool ok = _devices.TrySetDefaultPlaybackDevice(record.OriginalDeviceId);
            _store.Clear();
            return ok
                ? new SpeakerRestoreOutcome(true, $"{reason}: restored previous Windows default speakers.")
                : new SpeakerRestoreOutcome(false, $"{reason}: previous speaker endpoint is unavailable; cleared stale restore state.");
        }
        catch (Exception ex)
        {
            _store.Clear();
            return new SpeakerRestoreOutcome(false, $"{reason}: speaker restore failed ({ex.Message}); cleared stale restore state.");
        }
    }
}

public sealed class JsonFileRestoreStateStore : IRestoreStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _filePath;

    public JsonFileRestoreStateStore(string? filePath = null)
    {
        _filePath = filePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HearingAids",
            "restore-state.json");
    }

    public SpeakerRestoreRecord? Load()
    {
        try
        {
            if (!File.Exists(_filePath)) return null;
            string json = File.ReadAllText(_filePath);
            return JsonSerializer.Deserialize<SpeakerRestoreRecord>(json);
        }
        catch
        {
            // Corrupted state file should never crash app startup.
            Clear();
            return null;
        }
    }

    public void Save(SpeakerRestoreRecord record)
    {
        string? dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string tempPath = _filePath + ".tmp";
        string json = JsonSerializer.Serialize(record, JsonOptions);
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, _filePath, overwrite: true);
    }

    public void Clear()
    {
        try
        {
            if (File.Exists(_filePath))
                File.Delete(_filePath);
        }
        catch
        {
            // Ignore cleanup errors on shutdown.
        }
    }
}
