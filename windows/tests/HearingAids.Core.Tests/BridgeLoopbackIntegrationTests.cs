using System.Net;
using System.Net.Sockets;
using HearingAids.Core.Controller;
using HearingAids.Core.Protocol;
using Xunit;

namespace HearingAids.Core.Tests;

public sealed class BridgeLoopbackIntegrationTests
{
    [Fact]
    public async Task FullBidirectionalTcpLoopback_TransfersAllMessageTypesAndTriggersTimeoutNeutralization()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var client = new TcpClient { NoDelay = true };
        var acceptTask = listener.AcceptTcpClientAsync();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using var server = await acceptTask;
        server.NoDelay = true;

        var hostMessages = new List<BridgeMessage>();
        var clientMessages = new List<BridgeMessage>();
        var hostDisconnectedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var hostSession = new BridgeProtocolSession(
            server.GetStream(),
            EndpointRole.WindowsHost,
            heartbeatInterval: TimeSpan.FromMilliseconds(100),
            heartbeatTimeout: TimeSpan.FromMilliseconds(350));

        await using var iosSession = new BridgeProtocolSession(
            client.GetStream(),
            EndpointRole.IosClient,
            heartbeatInterval: TimeSpan.FromMilliseconds(100),
            heartbeatTimeout: TimeSpan.FromMilliseconds(350));

        var allReceivedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hostSession.MessageReceived += msg =>
        {
            lock (hostMessages)
            {
                hostMessages.Add(msg);
                if (hostMessages.Any(m => m is HelloMessage) &&
                    hostMessages.Any(m => m is GamepadStateMessage) &&
                    hostMessages.Any(m => m is AudioUpMessage) &&
                    hostMessages.Any(m => m is ControlSyncMessage))
                {
                    allReceivedTcs.TrySetResult();
                }
            }
        };
        hostSession.Disconnected += reason => hostDisconnectedTcs.TrySetResult(reason);

        var clientReceivedAllTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        iosSession.MessageReceived += msg =>
        {
            lock (clientMessages)
            {
                clientMessages.Add(msg);
                if (clientMessages.Any(m => m is HelloMessage) &&
                    clientMessages.Any(m => m is AudioDownMessage) &&
                    clientMessages.Any(m => m is RumbleStateMessage))
                {
                    clientReceivedAllTcs.TrySetResult();
                }
            }
        };

        hostSession.Start();
        iosSession.Start();

        await hostSession.SendAsync(new AudioDownMessage(new byte[ProtocolConstants.DownFrameBytes]));
        await hostSession.SendAsync(new RumbleStateMessage(180, 90, 200));

        await iosSession.SendAsync(new GamepadStateMessage(GamepadButtons.A | GamepadButtons.DPadUp, 255, 0, -32768, 32767, 0, 0));
        await iosSession.SendAsync(new AudioUpMessage(new byte[ProtocolConstants.UpFrameBytes]));
        await iosSession.SendAsync(new ControlSyncMessage(
            MicMode.IPhoneMic, 85, 70, 95, false, false,
            AudioSessionCategoryState.PlayAndRecord, BluetoothProfileState.A2dp,
            "AirPods Pro 2", "Xbox Wireless Controller"));

        await Task.WhenAll(allReceivedTcs.Task, clientReceivedAllTcs.Task)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Now freeze iOS heartbeats by pausing its send loop and verify host times out cleanly.
        iosSession.PauseHeartbeatsForTesting = true;
        string disconnectReason = await hostDisconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("timeout", disconnectReason, StringComparison.OrdinalIgnoreCase);
    }
}
