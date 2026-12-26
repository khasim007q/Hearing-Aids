using System.Text.Json;
using HearingAids.Core.Controller;
using HearingAids.Core.Protocol;
using Xunit;

namespace HearingAids.Core.Tests;

public sealed class ProtocolCodecTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "shared", "test-vectors", "protocol-vectors.json")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate shared/test-vectors/protocol-vectors.json");
    }

    [Fact]
    public void GoldenVectors_EncodeAndDecode_MatchBitForBit()
    {
        var jsonPath = Path.Combine(FindRepoRoot(), "shared", "test-vectors", "protocol-vectors.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
        var vectors = doc.RootElement.GetProperty("vectors");

        foreach (var v in vectors.EnumerateArray())
        {
            var name = v.GetProperty("name").GetString()!;
            var seq = v.GetProperty("sequence").GetUInt32();
            var expectedBytes = Convert.FromHexString(v.GetProperty("frameHex").GetString()!);
            var fields = v.GetProperty("fields");
            var msgType = (BridgeMessageType)v.GetProperty("type").GetByte();

            BridgeMessage constructed = msgType switch
            {
                BridgeMessageType.Hello => new HelloMessage(
                    fields.GetProperty("sampleRate").GetUInt32(),
                    fields.GetProperty("downChannels").GetByte(),
                    fields.GetProperty("upChannels").GetByte(),
                    fields.GetProperty("bitsPerSample").GetByte(),
                    fields.GetProperty("downFrameMs").GetByte(),
                    fields.GetProperty("upFrameMs").GetByte(),
                    (EndpointRole)fields.GetProperty("role").GetByte()),
                BridgeMessageType.Heartbeat => new HeartbeatMessage(
                    fields.GetProperty("timestampMs").GetInt64()),
                BridgeMessageType.AudioDown => new AudioDownMessage(
                    Convert.FromHexString(fields.GetProperty("pcmHex").GetString()!)),
                BridgeMessageType.AudioUp => new AudioUpMessage(
                    Convert.FromHexString(fields.GetProperty("pcmHex").GetString()!)),
                BridgeMessageType.GamepadState => new GamepadStateMessage(
                    (GamepadButtons)fields.GetProperty("buttons").GetUInt16(),
                    fields.GetProperty("leftTrigger").GetByte(),
                    fields.GetProperty("rightTrigger").GetByte(),
                    fields.GetProperty("leftThumbX").GetInt16(),
                    fields.GetProperty("leftThumbY").GetInt16(),
                    fields.GetProperty("rightThumbX").GetInt16(),
                    fields.GetProperty("rightThumbY").GetInt16()),
                BridgeMessageType.RumbleState => new RumbleStateMessage(
                    fields.GetProperty("largeMotor").GetByte(),
                    fields.GetProperty("smallMotor").GetByte(),
                    fields.GetProperty("durationMs").GetUInt16()),
                BridgeMessageType.ControlSync => new ControlSyncMessage(
                    (MicMode)fields.GetProperty("micMode").GetByte(),
                    fields.GetProperty("gameGain").GetByte(),
                    fields.GetProperty("chatGain").GetByte(),
                    fields.GetProperty("masterGain").GetByte(),
                    fields.GetProperty("micMuted").GetBoolean(),
                    fields.GetProperty("audioSharingLikelyActive").GetBoolean(),
                    (AudioSessionCategoryState)fields.GetProperty("sessionCategory").GetByte(),
                    (BluetoothProfileState)fields.GetProperty("bluetoothProfile").GetByte(),
                    fields.GetProperty("routeName").GetString()!,
                    fields.GetProperty("controllerName").GetString()!),
                _ => throw new InvalidOperationException($"Unknown vector type {msgType}")
            };

            var encoded = FrameCodec.Encode(constructed, seq);
            Assert.True(
                expectedBytes.SequenceEqual(encoded),
                $"Vector '{name}' encoded mismatch.\nExpected: {Convert.ToHexString(expectedBytes)}\nActual:   {Convert.ToHexString(encoded)}");

            var decoder = new FrameDecoder();
            decoder.Append(expectedBytes);
            Assert.True(decoder.TryReadFrame(out var decoded), $"Vector '{name}' failed to decode.");
            Assert.Equal(seq, decoded.Sequence);
            Assert.Equal(msgType, decoded.Message.MessageType);
            Assert.Equal(expectedBytes, FrameCodec.Encode(decoded.Message, decoded.Sequence));
        }
    }

    [Fact]
    public void Decoder_HandlesOneByteFragmentation_AndCoalescedFrames()
    {
        var f1 = FrameCodec.Encode(new HeartbeatMessage(123456789L), 1);
        var f2 = FrameCodec.Encode(new RumbleStateMessage(255, 127, 250), 2);
        var f3 = FrameCodec.Encode(new ControlSyncMessage(
            MicMode.IPhoneMic, 75, 45, 90, false, false,
            AudioSessionCategoryState.PlayAndRecord, BluetoothProfileState.A2dp,
            "Beats Studio³", "Xbox Wireless Controller"), 3);

        var stream = f1.Concat(f2).Concat(f3).ToArray();
        var decoder = new FrameDecoder();
        var received = new List<BridgeFrame>();

        // Feed 1 byte at a time to stress header/payload boundary parsing.
        for (int i = 0; i < stream.Length; i++)
        {
            decoder.Append(stream.AsSpan(i, 1));
            while (decoder.TryReadFrame(out var frame))
                received.Add(frame);
        }

        Assert.Equal(3, received.Count);
        Assert.Equal(1u, received[0].Sequence);
        Assert.Equal(123456789L, Assert.IsType<HeartbeatMessage>(received[0].Message).TimestampMs);
        Assert.Equal(2u, received[1].Sequence);
        Assert.Equal(255, Assert.IsType<RumbleStateMessage>(received[1].Message).LargeMotor);
        Assert.Equal(3u, received[2].Sequence);
        var ctrl = Assert.IsType<ControlSyncMessage>(received[2].Message);
        Assert.Equal("Beats Studio³", ctrl.RouteName);
        Assert.Equal("Xbox Wireless Controller", ctrl.ControllerName);
    }

    [Fact]
    public void Decoder_ResyncsAfterCorruptedPrefix_AndRejectsOversizedPayload()
    {
        var valid = FrameCodec.Encode(new RumbleStateMessage(10, 20, 30), 99);

        // Build a corrupted frame with valid magic "HAID" + version 1 + type AudioDown + illegal length 50000 (> MaxPayloadBytes)
        var oversizedHeader = new byte[]
        {
            0x48, 0x41, 0x49, 0x44, // HAID
            0x01,                   // version
            0x03,                   // AudioDown
            0x50, 0xC3,             // 50000 LE (> 16384 max)
            0x01, 0x00, 0x00, 0x00
        };
        var garbage = new byte[] { 0xDE, 0xAD, 0x48, 0x41, 0xFF, 0x00 };

        var combined = garbage.Concat(oversizedHeader).Concat(valid).ToArray();
        var decoder = new FrameDecoder();
        decoder.Append(combined);

        Assert.True(decoder.TryReadFrame(out var frame));
        Assert.Equal(99u, frame.Sequence);
        var rumble = Assert.IsType<RumbleStateMessage>(frame.Message);
        Assert.Equal(10, rumble.LargeMotor);
        Assert.Equal(20, rumble.SmallMotor);
        Assert.True(decoder.DroppedCorruptBytes > 0);
    }

    [Fact]
    public void ControlSync_ClampsOutOfRangeGains_AndTruncatesLongUtf8WithoutSplittingCodepoints()
    {
        var longEmojiRoute = string.Concat(Enumerable.Repeat("🎧", 50)); // 200 UTF-8 bytes (> 128 max)
        var msg = new ControlSyncMessage(
            MicMode.Off, 250, 101, 150, true, true,
            AudioSessionCategoryState.Playback, BluetoothProfileState.AudioSharing,
            longEmojiRoute, "Controller");

        var bytes = FrameCodec.Encode(msg, 7);
        var decoder = new FrameDecoder();
        decoder.Append(bytes);

        Assert.True(decoder.TryReadFrame(out var frame));
        var decoded = Assert.IsType<ControlSyncMessage>(frame.Message);
        Assert.Equal(100, decoded.GameGain);
        Assert.Equal(100, decoded.ChatGain);
        Assert.Equal(100, decoded.MasterGain);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(decoded.RouteName) <= 128);
        Assert.DoesNotContain('\uFFFD', decoded.RouteName);
    }

    [Fact]
    public void AudioDown_RejectsMisalignedStereoPcmPayload()
    {
        // Stereo 16-bit PCM must be a multiple of 4 bytes; 5 bytes is corrupt.
        var badAudioFrame = new byte[]
        {
            0x48, 0x41, 0x49, 0x44, 0x01, 0x03, 0x05, 0x00, 0x01, 0x00, 0x00, 0x00,
            0x01, 0x02, 0x03, 0x04, 0x05
        };
        var goodFrame = FrameCodec.Encode(new HeartbeatMessage(555), 2);

        var decoder = new FrameDecoder();
        decoder.Append(badAudioFrame.Concat(goodFrame).ToArray());

        Assert.True(decoder.TryReadFrame(out var frame));
        Assert.Equal(2u, frame.Sequence);
        Assert.IsType<HeartbeatMessage>(frame.Message);
        Assert.True(decoder.DroppedCorruptBytes > 0);
    }

    [Fact]
    public void BugM2_Decoder_RejectsInvalidUtf8AndZeroLengthAudioFrames()
    {
        // Zero-length AudioDown frame (must be rejected so empty frames cannot spoof liveness)
        var emptyAudio = new byte[] { 0x48, 0x41, 0x49, 0x44, 0x01, 0x03, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00 };

        // ControlSync with invalid UTF-8 byte 0xFF in routeName (length 1)
        var badUtf8Control = new byte[]
        {
            0x48, 0x41, 0x49, 0x44, 0x01, 0x07, 0x0A, 0x00, 0x02, 0x00, 0x00, 0x00,
            0x01, 0x50, 0x50, 0x50, 0x00, 0x01, 0x01, 0x01, 0x00, 0xFF
        };

        var valid = FrameCodec.Encode(new HeartbeatMessage(777), 3);
        var decoder = new FrameDecoder();
        decoder.Append(emptyAudio.Concat(badUtf8Control).Concat(valid).ToArray());

        Assert.True(decoder.TryReadFrame(out var frame));
        Assert.Equal(3u, frame.Sequence);
        Assert.IsType<HeartbeatMessage>(frame.Message);
        Assert.True(decoder.DroppedCorruptBytes >= emptyAudio.Length + badUtf8Control.Length);
    }

    [Fact]
    public void BugC5_ControlSync_TelemetryOnlyFlagRoundTripsWithoutBreakingGoldenVectors()
    {
        var telemetryOnly = new ControlSyncMessage(
            MicMode.IPhoneMic, 100, 100, 100, false, true,
            AudioSessionCategoryState.Playback, BluetoothProfileState.AudioSharing,
            "AirPods Pro 2 + Beats Studio3", "Xbox 1708",
            TelemetryOnly: true);

        var bytes = FrameCodec.Encode(telemetryOnly, 12);
        var decoder = new FrameDecoder();
        decoder.Append(bytes);

        Assert.True(decoder.TryReadFrame(out var frame));
        var decoded = Assert.IsType<ControlSyncMessage>(frame.Message);
        Assert.True(decoded.TelemetryOnly);
        Assert.Equal("AirPods Pro 2 + Beats Studio3", decoded.RouteName);
    }
}
