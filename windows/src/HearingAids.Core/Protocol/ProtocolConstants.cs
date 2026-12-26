namespace HearingAids.Core.Protocol;

public static class ProtocolConstants
{
    public static ReadOnlySpan<byte> Magic => "HAID"u8;

    public const byte Version = 1;
    public const int HeaderSize = 12;
    public const int MaxPayloadBytes = 16384;
    public const int MaxStringUtf8Bytes = 128;

    public const ushort DefaultBridgeTcpPort = 49420;
    public const int DefaultSampleRate = 48000;
    public const byte DefaultDownChannels = 2;
    public const byte DefaultUpChannels = 1;
    public const byte DefaultBitsPerSample = 16;
    public const byte DefaultDownFrameMs = 5;
    public const byte DefaultUpFrameMs = 10;

    public const int DownFrameSamplesPerChannel = 240; // 5 ms @ 48 kHz
    public const int DownFrameBytes = DownFrameSamplesPerChannel * DefaultDownChannels * sizeof(short); // 960 bytes
    public const int UpFrameSamples = 480; // 10 ms @ 48 kHz
    public const int UpFrameBytes = UpFrameSamples * sizeof(short); // 960 bytes

    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMilliseconds(500);
    public static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromMilliseconds(1500);
}

public enum BridgeMessageType : byte
{
    Hello = 1,
    Heartbeat = 2,
    AudioDown = 3,
    AudioUp = 4,
    GamepadState = 5,
    RumbleState = 6,
    ControlSync = 7
}

public enum EndpointRole : byte
{
    WindowsHost = 1,
    IosClient = 2
}

public enum MicMode : byte
{
    Off = 0,
    IPhoneMic = 1,
    HeadphoneHfp = 2
}

public enum AudioSessionCategoryState : byte
{
    Unknown = 0,
    Playback = 1,
    PlayAndRecord = 2
}

public enum BluetoothProfileState : byte
{
    Unknown = 0,
    A2dp = 1,
    Hfp = 2,
    AudioSharing = 3,
    BuiltInSpeaker = 4,
    Wired = 5
}
