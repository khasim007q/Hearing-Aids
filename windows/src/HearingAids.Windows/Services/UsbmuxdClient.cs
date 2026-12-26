using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
using System.Text;
using HearingAids.Core.Protocol;

namespace HearingAids.Windows.Services;

public sealed record ConnectedUsbDevice(int DeviceId, string SerialNumber);

public sealed record UsbmuxdConnectAttempt(
    TcpClient? Client,
    NetworkStream? Stream,
    int ResultCode,
    string? ErrorMessage)
{
    public bool Succeeded => Client is not null && Stream is not null && ResultCode == 0;
}

/// <summary>
/// Native Apple usbmuxd TCP client (127.0.0.1:27015).
/// Watches for USB-attached iPhones via the Listen stream (verifying Result=0)
/// and opens direct TCP_NODELAY tunnel connections to the iOS app's local NWListener port.
/// </summary>
public sealed class UsbmuxdClient : IAsyncDisposable
{
    private readonly ConcurrentDictionary<int, ConnectedUsbDevice> _usbDevices = new();
    private readonly CancellationTokenSource _cts = new();
    private Task? _watcherTask;
    private uint _tagCounter = 1;

    public event Action<string>? StatusChanged;
    public event Action<ConnectedUsbDevice>? DeviceAttached;
    public event Action<int>? DeviceDetached;

    public IReadOnlyCollection<ConnectedUsbDevice> AttachedUsbDevices =>
        _usbDevices.Values.OrderBy(d => d.DeviceId).ToArray();

    public void StartWatching()
    {
        _watcherTask ??= Task.Run(() => WatchLoopAsync(_cts.Token));
    }

    public async Task<UsbmuxdConnectAttempt> TryConnectToDeviceAsync(
        int deviceId,
        ushort devicePort,
        CancellationToken ct)
    {
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectTimeout.CancelAfter(TimeSpan.FromSeconds(3));
            await tcp.ConnectAsync(UsbmuxdProtocol.DefaultHost, UsbmuxdProtocol.DefaultPort, connectTimeout.Token)
                .ConfigureAwait(false);

            var stream = tcp.GetStream();
            uint tag = Interlocked.Increment(ref _tagCounter);
            byte[] connectPacket = UsbmuxdProtocol.BuildConnectPacket(tag, deviceId, devicePort);
            await stream.WriteAsync(connectPacket, connectTimeout.Token).ConfigureAwait(false);

            var response = await ReadUsbmuxdPacketAsync(stream, connectTimeout.Token).ConfigureAwait(false);
            if (response is UsbmuxdResult { ResultCode: 0 })
            {
                return new UsbmuxdConnectAttempt(tcp, stream, 0, null);
            }

            int code = response is UsbmuxdResult res ? res.ResultCode : -1;
            tcp.Dispose();
            return new UsbmuxdConnectAttempt(null, null, code, DescribeResultCode(code));
        }
        catch (Exception ex)
        {
            tcp.Dispose();
            return new UsbmuxdConnectAttempt(null, null, -1, ex.Message);
        }
    }

    private async Task WatchLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var tcp = new TcpClient { NoDelay = true };
                await tcp.ConnectAsync(UsbmuxdProtocol.DefaultHost, UsbmuxdProtocol.DefaultPort, ct)
                    .ConfigureAwait(false);

                using var stream = tcp.GetStream();
                uint tag = Interlocked.Increment(ref _tagCounter);
                byte[] listenPacket = UsbmuxdProtocol.BuildListenPacket(tag);
                await stream.WriteAsync(listenPacket, ct).ConfigureAwait(false);

                // Verify Listen acknowledgement (ResultCode == 0) before declaring watcher ready.
                var ack = await ReadUsbmuxdPacketAsync(stream, ct).ConfigureAwait(false);
                if (ack is UsbmuxdResult { ResultCode: not 0 } failedAck)
                {
                    StatusChanged?.Invoke($"usbmuxd Listen rejected (code {failedAck.ResultCode}) — retrying...");
                    await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                    continue;
                }

                StatusChanged?.Invoke("Watching USB for iPhone...");
                if (ack is UsbmuxdDeviceAttached earlyAttached && earlyAttached.IsUsb)
                {
                    RecordAttached(earlyAttached);
                }

                while (!ct.IsCancellationRequested)
                {
                    var msg = await ReadUsbmuxdPacketAsync(stream, ct).ConfigureAwait(false);
                    if (msg is null)
                        break;

                    switch (msg)
                    {
                        case UsbmuxdDeviceAttached attached when attached.IsUsb:
                            RecordAttached(attached);
                            break;

                        case UsbmuxdDeviceDetached detached:
                            if (_usbDevices.TryRemove(detached.DeviceId, out _))
                                DeviceDetached?.Invoke(detached.DeviceId);
                            break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                StatusChanged?.Invoke("Waiting for Apple Mobile Device Support (usbmuxd on 127.0.0.1:27015)...");
            }
            finally
            {
                // Always clear stale device list on EOF or error so dead DeviceIDs never linger.
                foreach (var id in _usbDevices.Keys.ToArray())
                {
                    if (_usbDevices.TryRemove(id, out _))
                        DeviceDetached?.Invoke(id);
                }
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void RecordAttached(UsbmuxdDeviceAttached attached)
    {
        var dev = new ConnectedUsbDevice(attached.DeviceId, attached.SerialNumber);
        _usbDevices[attached.DeviceId] = dev;
        DeviceAttached?.Invoke(dev);
    }

    private static string DescribeResultCode(int code) => code switch
    {
        0 => "OK",
        2 => "BadDevice (device disconnected)",
        3 => "ConnectionRefused (open Hearing Aids app on iPhone)",
        _ => $"usbmuxd error code {code}"
    };

    private static async Task<UsbmuxdMessage?> ReadUsbmuxdPacketAsync(NetworkStream stream, CancellationToken ct)
    {
        var header = new byte[UsbmuxdProtocol.HeaderLength];
        if (!await ReadExactAsync(stream, header, ct).ConfigureAwait(false))
            return null;

        uint totalLength = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4));
        if (totalLength < UsbmuxdProtocol.HeaderLength || totalLength > 1024 * 1024)
            throw new InvalidDataException($"Invalid usbmuxd packet length: {totalLength}");

        int payloadLength = (int)(totalLength - UsbmuxdProtocol.HeaderLength);
        var payload = new byte[payloadLength];
        if (!await ReadExactAsync(stream, payload, ct).ConfigureAwait(false))
            return null;

        string xml = Encoding.UTF8.GetString(payload);
        return UsbmuxdProtocol.ParsePlistPayload(xml);
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct)
                .ConfigureAwait(false);
            if (read == 0) return false;
            offset += read;
        }
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        try { _cts.Cancel(); } catch { }
        if (_watcherTask is not null)
        {
            try { await _watcherTask.ConfigureAwait(false); } catch { }
        }
        _cts.Dispose();
    }
}
