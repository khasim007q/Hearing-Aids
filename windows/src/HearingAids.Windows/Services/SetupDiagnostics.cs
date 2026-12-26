using System.Net.Sockets;
using HearingAids.Core.Protocol;
using Nefarius.ViGEm.Client;

namespace HearingAids.Windows.Services;

public sealed record DiagnosticCheckItem(string Name, bool IsReady, string Detail);

public static class SetupDiagnostics
{
    public static async Task<IReadOnlyList<DiagnosticCheckItem>> RunChecksAsync()
    {
        var items = new List<DiagnosticCheckItem>();

        // 1. Apple Mobile Device Support (usbmuxd on 127.0.0.1:27015)
        bool usbmuxdOk = await ProbeTcpAsync(UsbmuxdProtocol.DefaultHost, UsbmuxdProtocol.DefaultPort).ConfigureAwait(false);
        items.Add(new DiagnosticCheckItem(
            "Apple USB Driver (usbmuxd)",
            usbmuxdOk,
            usbmuxdOk
                ? "Running on 127.0.0.1:27015 (ready for Lightning USB)."
                : "Not detected. Install Apple Devices (Microsoft Store) or iTunes for Windows."));

        // 2. ViGEmBus Virtual Xbox 360 Driver
        bool vigemOk = ProbeVigemBus();
        items.Add(new DiagnosticCheckItem(
            "ViGEmBus Gamepad Driver",
            vigemOk,
            vigemOk
                ? "Installed (virtual Xbox 360 controller + rumble ready)."
                : "Not installed. Install ViGEmBus_1.22.0_x64_x86_arm64.exe for Xbox controller support."));

        // 3. Virtual Audio Cables (VB-Cable / Hi-Fi Cable / VoiceMeeter)
        var playbackDevices = WasapiAudioHost.EnumeratePlaybackDevices();
        int virtualCount = playbackDevices.Count(d => d.IsVirtualHint);
        bool audioReady = virtualCount >= 2;
        items.Add(new DiagnosticCheckItem(
            "Virtual Audio Endpoints",
            audioReady,
            virtualCount switch
            {
                >= 3 => $"Found {virtualCount} virtual playback endpoints (Full Dual-Channel ChatMix + Mic ready).",
                2 => "Found 2 virtual endpoints (Single-Channel + Mic ready; add 1 more for Dual-Channel ChatMix).",
                1 => "Found 1 virtual endpoint. Add VB-Cable + Hi-Fi Cable or VoiceMeeter for quiet speakers + Discord mic.",
                _ => "None detected. Install VB-Cable / VB Hi-Fi Cable or VoiceMeeter to route PC audio & Discord mic."
            }));

        // 4. Xbox Model 1708 BLE firmware recommendation (informational)
        items.Add(new DiagnosticCheckItem(
            "Xbox Controller (Model 1708) Tip",
            true,
            "For best Bluetooth coexistence with AirPods Pro 2 / Beats Studio 3, update controller firmware once via Windows Xbox Accessories app to enable BLE."));

        return items;
    }

    private static async Task<bool> ProbeTcpAsync(string host, int port)
    {
        try
        {
            using var tcp = new TcpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            await tcp.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            return tcp.Connected;
        }
        catch
        {
            return false;
        }
    }

    private static bool ProbeVigemBus()
    {
        try
        {
            using var client = new ViGEmClient();
            return true;
        }
        catch
        {
            return false;
        }
    }
}
