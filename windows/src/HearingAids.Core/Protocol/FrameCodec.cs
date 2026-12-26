using System.Buffers.Binary;
using System.Text;
using HearingAids.Core.Controller;

namespace HearingAids.Core.Protocol;

public static class FrameCodec
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static byte[] Encode(BridgeMessage message, uint sequence)
    {
        byte[] payload = EncodePayload(message);
        if (payload.Length > ProtocolConstants.MaxPayloadBytes)
            throw new ArgumentException($"Payload size {payload.Length} exceeds max {ProtocolConstants.MaxPayloadBytes}.", nameof(message));

        var frame = new byte[ProtocolConstants.HeaderSize + payload.Length];
        ProtocolConstants.Magic.CopyTo(frame.AsSpan(0, 4));
        frame[4] = ProtocolConstants.Version;
        frame[5] = (byte)message.MessageType;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(6, 2), (ushort)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(8, 4), sequence);
        payload.CopyTo(frame.AsSpan(ProtocolConstants.HeaderSize));
        return frame;
    }

    private static byte[] EncodePayload(BridgeMessage message)
    {
        switch (message)
        {
            case HelloMessage h:
            {
                var buf = new byte[12];
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), h.SampleRate);
                buf[4] = h.DownChannels;
                buf[5] = h.UpChannels;
                buf[6] = h.BitsPerSample;
                buf[7] = h.DownFrameMs;
                buf[8] = h.UpFrameMs;
                buf[9] = (byte)h.Role;
                buf[10] = 0;
                buf[11] = 0;
                return buf;
            }
            case HeartbeatMessage hb:
            {
                var buf = new byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(buf, hb.TimestampMs);
                return buf;
            }
            case AudioDownMessage ad:
                if (ad.PcmBytes.Length == 0 || ad.PcmBytes.Length % 4 != 0)
                    throw new ArgumentException("AudioDown PCM length must be a positive multiple of 4 bytes (stereo 16-bit).", nameof(message));
                return ad.PcmBytes;
            case AudioUpMessage au:
                if (au.PcmBytes.Length == 0 || au.PcmBytes.Length % 2 != 0)
                    throw new ArgumentException("AudioUp PCM length must be a positive multiple of 2 bytes (mono 16-bit).", nameof(message));
                return au.PcmBytes;
            case GamepadStateMessage gp:
            {
                var buf = new byte[12];
                BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0, 2), (ushort)gp.Buttons);
                buf[2] = gp.LeftTrigger;
                buf[3] = gp.RightTrigger;
                BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(4, 2), gp.LeftThumbX);
                BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(6, 2), gp.LeftThumbY);
                BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(8, 2), gp.RightThumbX);
                BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(10, 2), gp.RightThumbY);
                return buf;
            }
            case RumbleStateMessage rb:
            {
                var buf = new byte[4];
                buf[0] = rb.LargeMotor;
                buf[1] = rb.SmallMotor;
                BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2, 2), rb.DurationMs);
                return buf;
            }
            case ControlSyncMessage cs:
            {
                var routeBytes = TruncateUtf8Bytes(cs.RouteName, ProtocolConstants.MaxStringUtf8Bytes);
                var ctrlBytes = TruncateUtf8Bytes(cs.ControllerName, ProtocolConstants.MaxStringUtf8Bytes);
                var buf = new byte[9 + routeBytes.Length + ctrlBytes.Length];
                buf[0] = (byte)cs.MicMode;
                buf[1] = Math.Clamp(cs.GameGain, (byte)0, (byte)100);
                buf[2] = Math.Clamp(cs.ChatGain, (byte)0, (byte)100);
                buf[3] = Math.Clamp(cs.MasterGain, (byte)0, (byte)100);
                byte flags = 0;
                if (cs.MicMuted) flags |= 0x01;
                if (cs.AudioSharingLikelyActive) flags |= 0x02;
                if (cs.TelemetryOnly) flags |= 0x04;
                buf[4] = flags;
                buf[5] = (byte)cs.SessionCategory;
                buf[6] = (byte)cs.BluetoothProfile;
                buf[7] = (byte)routeBytes.Length;
                buf[8] = (byte)ctrlBytes.Length;
                routeBytes.CopyTo(buf.AsSpan(9));
                ctrlBytes.CopyTo(buf.AsSpan(9 + routeBytes.Length));
                return buf;
            }
            default:
                throw new NotSupportedException($"Unsupported message type: {message.GetType().Name}");
        }
    }

    internal static bool TryDecodePayload(BridgeMessageType type, ReadOnlySpan<byte> payload, out BridgeMessage? message)
    {
        message = null;
        switch (type)
        {
            case BridgeMessageType.Hello:
                if (payload.Length != 12) return false;
                if (payload[9] is not (1 or 2)) return false;
                message = new HelloMessage(
                    BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4)),
                    payload[4],
                    payload[5],
                    payload[6],
                    payload[7],
                    payload[8],
                    (EndpointRole)payload[9]);
                return true;

            case BridgeMessageType.Heartbeat:
                if (payload.Length != 8) return false;
                message = new HeartbeatMessage(BinaryPrimitives.ReadInt64LittleEndian(payload));
                return true;

            case BridgeMessageType.AudioDown:
                if (payload.Length == 0 || payload.Length % 4 != 0) return false;
                message = new AudioDownMessage(payload.ToArray());
                return true;

            case BridgeMessageType.AudioUp:
                if (payload.Length == 0 || payload.Length % 2 != 0) return false;
                message = new AudioUpMessage(payload.ToArray());
                return true;

            case BridgeMessageType.GamepadState:
                if (payload.Length != 12) return false;
                message = new GamepadStateMessage(
                    (GamepadButtons)BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(0, 2)),
                    payload[2],
                    payload[3],
                    BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(4, 2)),
                    BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(6, 2)),
                    BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(8, 2)),
                    BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(10, 2)));
                return true;

            case BridgeMessageType.RumbleState:
                if (payload.Length != 4) return false;
                message = new RumbleStateMessage(
                    payload[0],
                    payload[1],
                    BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(2, 2)));
                return true;

            case BridgeMessageType.ControlSync:
                if (payload.Length < 9) return false;
                if (payload[0] > (byte)MicMode.HeadphoneHfp) return false;
                if (payload[5] > (byte)AudioSessionCategoryState.PlayAndRecord) return false;
                if (payload[6] > (byte)BluetoothProfileState.Wired) return false;
                int routeLen = payload[7];
                int ctrlLen = payload[8];
                if (routeLen > ProtocolConstants.MaxStringUtf8Bytes || ctrlLen > ProtocolConstants.MaxStringUtf8Bytes) return false;
                if (payload.Length != 9 + routeLen + ctrlLen) return false;

                string route;
                string ctrl;
                try
                {
                    route = StrictUtf8.GetString(payload.Slice(9, routeLen));
                    ctrl = StrictUtf8.GetString(payload.Slice(9 + routeLen, ctrlLen));
                }
                catch (DecoderFallbackException)
                {
                    return false;
                }

                message = new ControlSyncMessage(
                    (MicMode)payload[0],
                    Math.Clamp(payload[1], (byte)0, (byte)100),
                    Math.Clamp(payload[2], (byte)0, (byte)100),
                    Math.Clamp(payload[3], (byte)0, (byte)100),
                    (payload[4] & 0x01) != 0,
                    (payload[4] & 0x02) != 0,
                    (AudioSessionCategoryState)payload[5],
                    (BluetoothProfileState)payload[6],
                    route,
                    ctrl,
                    TelemetryOnly: (payload[4] & 0x04) != 0);
                return true;

            default:
                return false;
        }
    }

    private static byte[] TruncateUtf8Bytes(string? value, int maxBytes)
    {
        if (string.IsNullOrEmpty(value)) return Array.Empty<byte>();
        if (Encoding.UTF8.GetByteCount(value) <= maxBytes)
            return Encoding.UTF8.GetBytes(value);

        var sb = new StringBuilder();
        int used = 0;
        Span<byte> scratch = stackalloc byte[4];
        foreach (var rune in value.EnumerateRunes())
        {
            int len = rune.EncodeToUtf8(scratch);
            if (used + len > maxBytes) break;
            sb.Append(rune.ToString());
            used += len;
        }

        return Encoding.UTF8.GetBytes(sb.ToString());
    }
}

public sealed class FrameDecoder
{
    private byte[] _buffer = new byte[4096];
    private int _readOffset;
    private int _writeOffset;

    public long DroppedCorruptBytes { get; private set; }
    public int BufferedBytes => _writeOffset - _readOffset;

    public void Append(ReadOnlySpan<byte> chunk)
    {
        if (chunk.IsEmpty) return;

        CompactIfNeeded(chunk.Length);
        if (_writeOffset + chunk.Length > _buffer.Length)
        {
            int needed = BufferedBytes + chunk.Length;
            int newSize = Math.Max(_buffer.Length * 2, needed);
            var next = new byte[newSize];
            Buffer.BlockCopy(_buffer, _readOffset, next, 0, BufferedBytes);
            _writeOffset = BufferedBytes;
            _readOffset = 0;
            _buffer = next;
        }

        chunk.CopyTo(_buffer.AsSpan(_writeOffset));
        _writeOffset += chunk.Length;
    }

    public bool TryReadFrame(out BridgeFrame frame)
    {
        frame = default;

        while (true)
        {
            var span = _buffer.AsSpan(_readOffset, BufferedBytes);
            if (span.Length < 4)
                return false;

            int magicIdx = span.IndexOf(ProtocolConstants.Magic);
            if (magicIdx < 0)
            {
                int drop = Math.Max(0, span.Length - 3);
                _readOffset += drop;
                DroppedCorruptBytes += drop;
                CompactIfEmpty();
                return false;
            }

            if (magicIdx > 0)
            {
                _readOffset += magicIdx;
                DroppedCorruptBytes += magicIdx;
                span = _buffer.AsSpan(_readOffset, BufferedBytes);
            }

            if (span.Length < ProtocolConstants.HeaderSize)
                return false;

            byte version = span[4];
            byte rawType = span[5];
            ushort payloadLength = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(6, 2));
            uint sequence = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(8, 4));

            if (!IsHeaderPlausible(version, rawType, payloadLength))
            {
                _readOffset += 1;
                DroppedCorruptBytes += 1;
                continue;
            }

            int totalLength = ProtocolConstants.HeaderSize + payloadLength;
            if (span.Length < totalLength)
                return false;

            var payloadSpan = span.Slice(ProtocolConstants.HeaderSize, payloadLength);
            if (!FrameCodec.TryDecodePayload((BridgeMessageType)rawType, payloadSpan, out var msg) || msg is null)
            {
                _readOffset += 1;
                DroppedCorruptBytes += 1;
                continue;
            }

            _readOffset += totalLength;
            CompactIfEmpty();
            frame = new BridgeFrame(sequence, msg);
            return true;
        }
    }

    public void Reset()
    {
        _readOffset = 0;
        _writeOffset = 0;
    }

    private static bool IsHeaderPlausible(byte version, byte rawType, ushort payloadLength)
    {
        if (version != ProtocolConstants.Version) return false;
        if (payloadLength > ProtocolConstants.MaxPayloadBytes) return false;

        return (BridgeMessageType)rawType switch
        {
            BridgeMessageType.Hello => payloadLength == 12,
            BridgeMessageType.Heartbeat => payloadLength == 8,
            BridgeMessageType.AudioDown => payloadLength > 0 && payloadLength % 4 == 0,
            BridgeMessageType.AudioUp => payloadLength > 0 && payloadLength % 2 == 0,
            BridgeMessageType.GamepadState => payloadLength == 12,
            BridgeMessageType.RumbleState => payloadLength == 4,
            BridgeMessageType.ControlSync => payloadLength >= 9 && payloadLength <= 9 + (ProtocolConstants.MaxStringUtf8Bytes * 2),
            _ => false
        };
    }

    private void CompactIfNeeded(int incoming)
    {
        if (_readOffset == 0) return;
        if (_writeOffset + incoming <= _buffer.Length && _readOffset < _buffer.Length / 2) return;

        int remaining = BufferedBytes;
        if (remaining > 0)
            Buffer.BlockCopy(_buffer, _readOffset, _buffer, 0, remaining);
        _readOffset = 0;
        _writeOffset = remaining;
    }

    private void CompactIfEmpty()
    {
        if (_readOffset == _writeOffset)
        {
            _readOffset = 0;
            _writeOffset = 0;
        }
    }
}
