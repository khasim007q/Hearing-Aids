using System.Diagnostics;

namespace HearingAids.Core.Protocol;

/// <summary>
/// Multiplexed TCP_NODELAY framed session managing HELLO handshake,
/// strictly ordered thread-safe packet transmission, 500 ms heartbeats,
/// and 1.5 s liveness watchdog.
/// </summary>
public sealed class BridgeProtocolSession : IAsyncDisposable
{
    private readonly Stream _stream;
    private readonly EndpointRole _role;
    private readonly TimeSpan _heartbeatInterval;
    private readonly TimeSpan _heartbeatTimeout;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();

    private uint _sequence;
    private long _lastReceiveTimestamp = Stopwatch.GetTimestamp();
    private int _disconnectedFired;
    private int _started;

    private Task? _readTask;
    private Task? _heartbeatTask;

    public BridgeProtocolSession(
        Stream stream,
        EndpointRole role,
        TimeSpan? heartbeatInterval = null,
        TimeSpan? heartbeatTimeout = null)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _role = role;
        _heartbeatInterval = heartbeatInterval ?? ProtocolConstants.HeartbeatInterval;
        _heartbeatTimeout = heartbeatTimeout ?? ProtocolConstants.HeartbeatTimeout;
    }

    public event Action<BridgeMessage>? MessageReceived;
    public event Action<string>? Disconnected;

    public bool IsConnected => Volatile.Read(ref _disconnectedFired) == 0 && Volatile.Read(ref _started) == 1;
    public bool PauseHeartbeatsForTesting { get; set; }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("Session already started.");

        Volatile.Write(ref _lastReceiveTimestamp, Stopwatch.GetTimestamp());
        _readTask = Task.Run(() => ReadLoopAsync(_cts.Token));
        _heartbeatTask = Task.Run(() => HeartbeatLoopAsync(_cts.Token));

        _ = SendAsync(HelloMessage.CreateDefault(_role));
    }

    public async Task<bool> SendAsync(BridgeMessage message, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disconnectedFired) != 0) return false;

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, cancellationToken);
            await _writeLock.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disconnectedFired) != 0) return false;
                // Assign sequence inside _writeLock so wire sequence order strictly matches send order.
                uint seq = unchecked(++_sequence);
                byte[] encoded = FrameCodec.Encode(message, seq);
                await _stream.WriteAsync(encoded, linked.Token).ConfigureAwait(false);
                return true;
            }
            finally
            {
                _writeLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (Exception ex)
        {
            TriggerDisconnect($"Write failed: {ex.Message}");
            return false;
        }
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        var decoder = new FrameDecoder();
        var buffer = new byte[8192];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int read = await _stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read == 0)
                {
                    TriggerDisconnect("Remote peer closed connection.");
                    return;
                }

                decoder.Append(buffer.AsSpan(0, read));
                while (decoder.TryReadFrame(out var frame))
                {
                    Volatile.Write(ref _lastReceiveTimestamp, Stopwatch.GetTimestamp());
                    try
                    {
                        MessageReceived?.Invoke(frame.Message);
                    }
                    catch
                    {
                        // Listener errors must never kill the transport read loop.
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown or heartbeat timeout.
        }
        catch (Exception ex)
        {
            TriggerDisconnect($"Read failed: {ex.Message}");
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_heartbeatInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                long lastTicks = Volatile.Read(ref _lastReceiveTimestamp);
                TimeSpan elapsed = Stopwatch.GetElapsedTime(lastTicks);
                if (elapsed > _heartbeatTimeout)
                {
                    TriggerDisconnect($"Heartbeat timeout after {elapsed.TotalMilliseconds:F0} ms.");
                    return;
                }

                if (!PauseHeartbeatsForTesting)
                {
                    long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    await SendAsync(new HeartbeatMessage(nowMs), ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
    }

    private void TriggerDisconnect(string reason)
    {
        if (Interlocked.Exchange(ref _disconnectedFired, 1) != 0)
            return;

        try { _cts.Cancel(); } catch { }
        try { _stream.Dispose(); } catch { }
        try { Disconnected?.Invoke(reason); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        TriggerDisconnect("Session disposed.");
        if (_readTask is not null)
        {
            try { await _readTask.ConfigureAwait(false); } catch { }
        }
        if (_heartbeatTask is not null)
        {
            try { await _heartbeatTask.ConfigureAwait(false); } catch { }
        }

        // Wait briefly for any in-flight writer before disposing _writeLock.
        try
        {
            if (await _writeLock.WaitAsync(250).ConfigureAwait(false))
                _writeLock.Release();
        }
        catch { }

        _writeLock.Dispose();
        _cts.Dispose();
    }
}
