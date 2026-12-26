using HearingAids.Core.AudioRouting;
using Xunit;

namespace HearingAids.Core.Tests;

public sealed class SpeakerRestoreTests
{
    private sealed class FakeDeviceController : IDefaultAudioDeviceController
    {
        public string? CurrentDefaultId { get; set; }
        public HashSet<string> ExistingDeviceIds { get; } = new(StringComparer.Ordinal);
        public List<string> SwitchHistory { get; } = new();

        public string? GetDefaultPlaybackDeviceId() => CurrentDefaultId;

        public bool TrySetDefaultPlaybackDevice(string deviceId)
        {
            if (!ExistingDeviceIds.Contains(deviceId))
                return false;
            CurrentDefaultId = deviceId;
            SwitchHistory.Add(deviceId);
            return true;
        }
    }

    private sealed class InMemoryRestoreStore : IRestoreStateStore
    {
        public SpeakerRestoreRecord? Record { get; private set; }
        public SpeakerRestoreRecord? Load() => Record;
        public void Save(SpeakerRestoreRecord record) => Record = record;
        public void Clear() => Record = null;
    }

    [Fact]
    public void ConnectDisconnect_SwitchesToVirtualAndRestoresOriginalSpeaker()
    {
        var devices = new FakeDeviceController { CurrentDefaultId = "realtek-speakers" };
        devices.ExistingDeviceIds.UnionWith(new[] { "realtek-speakers", "vb-cable-game" });
        var store = new InMemoryRestoreStore();
        var sm = new SpeakerRestoreStateMachine(devices, store);

        var switchResult = sm.OnBridgeConnected("vb-cable-game", autoSwitchEnabled: true);
        Assert.True(switchResult.Switched);
        Assert.Equal("vb-cable-game", devices.CurrentDefaultId);
        Assert.NotNull(store.Record);
        Assert.Equal("realtek-speakers", store.Record!.OriginalDeviceId);

        var restoreResult = sm.OnBridgeDisconnected();
        Assert.True(restoreResult.Restored);
        Assert.Equal("realtek-speakers", devices.CurrentDefaultId);
        Assert.Null(store.Record);
    }

    [Fact]
    public void DoubleConnectWhileAlreadySwitched_NeverOverwritesOriginalSpeakerWithVirtualDevice()
    {
        var devices = new FakeDeviceController { CurrentDefaultId = "realtek-speakers" };
        devices.ExistingDeviceIds.UnionWith(new[] { "realtek-speakers", "vb-cable-game" });
        var store = new InMemoryRestoreStore();
        var sm = new SpeakerRestoreStateMachine(devices, store);

        sm.OnBridgeConnected("vb-cable-game", autoSwitchEnabled: true);
        // Simulate abrupt USB re-attach before disconnect handler ran
        sm.OnBridgeConnected("vb-cable-game", autoSwitchEnabled: true);

        Assert.Equal("realtek-speakers", store.Record!.OriginalDeviceId);

        sm.OnBridgeDisconnected();
        Assert.Equal("realtek-speakers", devices.CurrentDefaultId);
    }

    [Fact]
    public void CrashRecoveryOnStartup_RestoresPersistedSpeakerFromDiskAndClearsState()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"ha-restore-test-{Guid.NewGuid():N}.json");
        try
        {
            var fileStore = new JsonFileRestoreStateStore(tempFile);

            // Process 1 connects, switches speakers, and "crashes" without calling OnBridgeDisconnected
            var devicesBeforeCrash = new FakeDeviceController { CurrentDefaultId = "desktop-speakers" };
            devicesBeforeCrash.ExistingDeviceIds.UnionWith(new[] { "desktop-speakers", "vb-cable-game" });
            var sm1 = new SpeakerRestoreStateMachine(devicesBeforeCrash, fileStore);
            sm1.OnBridgeConnected("vb-cable-game", autoSwitchEnabled: true);
            Assert.True(File.Exists(tempFile));

            // Process 2 starts up while Windows is still stuck on vb-cable-game
            var devicesAfterCrash = new FakeDeviceController { CurrentDefaultId = "vb-cable-game" };
            devicesAfterCrash.ExistingDeviceIds.UnionWith(new[] { "desktop-speakers", "vb-cable-game" });
            var sm2 = new SpeakerRestoreStateMachine(devicesAfterCrash, fileStore);
            var recovery = sm2.RecoverFromPriorCrash();

            Assert.True(recovery.Restored);
            Assert.Equal("desktop-speakers", devicesAfterCrash.CurrentDefaultId);
            Assert.False(File.Exists(tempFile));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void AutoSwitchDisabled_LeavesWindowsDefaultSpeakersUntouched()
    {
        var devices = new FakeDeviceController { CurrentDefaultId = "voicemeeter-vaio" };
        devices.ExistingDeviceIds.UnionWith(new[] { "voicemeeter-vaio", "vb-cable-game" });
        var store = new InMemoryRestoreStore();
        var sm = new SpeakerRestoreStateMachine(devices, store);

        var res = sm.OnBridgeConnected("vb-cable-game", autoSwitchEnabled: false);
        Assert.False(res.Switched);
        Assert.Equal("voicemeeter-vaio", devices.CurrentDefaultId);
        Assert.Empty(devices.SwitchHistory);
        Assert.Null(store.Record);
    }

    [Fact]
    public void MissingOriginalSpeakerOnRestore_ClearsStaleStateWithoutThrowing()
    {
        var devices = new FakeDeviceController { CurrentDefaultId = "usb-dac-removed" };
        devices.ExistingDeviceIds.UnionWith(new[] { "usb-dac-removed", "vb-cable-game" });
        var store = new InMemoryRestoreStore();
        var sm = new SpeakerRestoreStateMachine(devices, store);

        sm.OnBridgeConnected("vb-cable-game", autoSwitchEnabled: true);
        // User unplugged their USB DAC while playing
        devices.ExistingDeviceIds.Remove("usb-dac-removed");

        var restore = sm.OnBridgeDisconnected();
        Assert.False(restore.Restored);
        Assert.Contains("unavailable", restore.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(store.Record);
    }
}
