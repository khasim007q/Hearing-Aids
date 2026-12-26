using System.IO;
using System.Text.Json;
using HearingAids.Core.Protocol;

namespace HearingAids.Windows.Services;

public sealed class AppSettings
{
    public string? MainPlaybackDeviceId { get; set; }
    public string? ChatPlaybackDeviceId { get; set; }
    public string? VirtualMicDeviceId { get; set; }
    public bool AutoSwitchDefaultSpeakers { get; set; } = true;
    public MicMode MicMode { get; set; } = MicMode.IPhoneMic;
    public bool MicMuted { get; set; }
    public byte GameGain { get; set; } = 100;
    public byte ChatGain { get; set; } = 100;
    public byte MasterGain { get; set; } = 100;
}

public static class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "HearingAids",
        "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new AppSettings();
            var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath));
            return loaded ?? new AppSettings();
        }
        catch
        {
            return new AppSettings();
        }
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            string? dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(settings, JsonOptions));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch
        {
            // Never crash UI on disk save contention.
        }
    }
}
