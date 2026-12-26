using HearingAids.Core.Controller;

namespace HearingAids.Core.Protocol;

public abstract record BridgeMessage(BridgeMessageType MessageType);

public sealed record HelloMessage(
    uint SampleRate,
    byte DownChannels,
    byte UpChannels,
    byte BitsPerSample,
    byte DownFrameMs,
    byte UpFrameMs,
    EndpointRole Role) : BridgeMessage(BridgeMessageType.Hello)
{
    public static HelloMessage CreateDefault(EndpointRole role) => new(
        ProtocolConstants.DefaultSampleRate,
        ProtocolConstants.DefaultDownChannels,
        ProtocolConstants.DefaultUpChannels,
        ProtocolConstants.DefaultBitsPerSample,
        ProtocolConstants.DefaultDownFrameMs,
        ProtocolConstants.DefaultUpFrameMs,
        role);
}

public sealed record HeartbeatMessage(long TimestampMs) : BridgeMessage(BridgeMessageType.Heartbeat);

public sealed record AudioDownMessage(byte[] PcmBytes) : BridgeMessage(BridgeMessageType.AudioDown);

public sealed record AudioUpMessage(byte[] PcmBytes) : BridgeMessage(BridgeMessageType.AudioUp);

public sealed record GamepadStateMessage(
    GamepadButtons Buttons,
    byte LeftTrigger,
    byte RightTrigger,
    short LeftThumbX,
    short LeftThumbY,
    short RightThumbX,
    short RightThumbY) : BridgeMessage(BridgeMessageType.GamepadState)
{
    public static GamepadStateMessage Neutral { get; } = new(GamepadButtons.None, 0, 0, 0, 0, 0, 0);
}

public sealed record RumbleStateMessage(
    byte LargeMotor,
    byte SmallMotor,
    ushort DurationMs) : BridgeMessage(BridgeMessageType.RumbleState)
{
    public static RumbleStateMessage Off { get; } = new(0, 0, 0);
}

public sealed record ControlSyncMessage(
    MicMode MicMode,
    byte GameGain,
    byte ChatGain,
    byte MasterGain,
    bool MicMuted,
    bool AudioSharingLikelyActive,
    AudioSessionCategoryState SessionCategory,
    BluetoothProfileState BluetoothProfile,
    string RouteName,
    string ControllerName,
    bool TelemetryOnly = false) : BridgeMessage(BridgeMessageType.ControlSync);

public readonly record struct BridgeFrame(uint Sequence, BridgeMessage Message);
