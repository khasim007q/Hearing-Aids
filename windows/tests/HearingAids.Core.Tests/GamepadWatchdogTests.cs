using HearingAids.Core.Controller;
using HearingAids.Core.Protocol;
using Xunit;

namespace HearingAids.Core.Tests;

public sealed class GamepadWatchdogTests
{
    [Fact]
    public void EvaluateTimeout_After1500msWithoutPackets_NeutralizesStuckInputsAndRumble()
    {
        var watchdog = new GamepadWatchdog(ProtocolConstants.HeartbeatTimeout);
        var t0 = new DateTimeOffset(2026, 12, 27, 0, 0, 0, TimeSpan.Zero);

        var active = new GamepadStateMessage(
            GamepadButtons.A | GamepadButtons.RightShoulder,
            LeftTrigger: 255,
            RightTrigger: 200,
            LeftThumbX: short.MinValue,
            LeftThumbY: short.MaxValue,
            RightThumbX: 12000,
            RightThumbY: -12000);

        watchdog.OnGamepadPacket(active, t0);

        // At +1000 ms (within 1500 ms timeout): no reset yet
        Assert.False(watchdog.CheckTimeout(t0.AddMilliseconds(1000), out _));

        // At +1501 ms (past timeout): must emit neutral state + clear active flag
        Assert.True(watchdog.CheckTimeout(t0.AddMilliseconds(1501), out var resetState));
        Assert.Equal(GamepadStateMessage.Neutral, resetState);

        // Calling again immediately should NOT spam duplicate neutral resets
        Assert.False(watchdog.CheckTimeout(t0.AddMilliseconds(2000), out _));
    }

    [Fact]
    public void HeartbeatRefresh_PreventsFalseTimeoutWhileHoldingSteadyButton()
    {
        var watchdog = new GamepadWatchdog(ProtocolConstants.HeartbeatTimeout);
        var t0 = new DateTimeOffset(2026, 12, 27, 0, 0, 0, TimeSpan.Zero);

        watchdog.OnGamepadPacket(new GamepadStateMessage(GamepadButtons.A, 0, 0, 0, 32767, 0, 0), t0);
        watchdog.OnHeartbeat(t0.AddMilliseconds(1000));

        // 1400 ms after heartbeat (2400 ms after gamepad packet): still alive
        Assert.False(watchdog.CheckTimeout(t0.AddMilliseconds(2400), out _));

        // 1501 ms after heartbeat: now times out
        Assert.True(watchdog.CheckTimeout(t0.AddMilliseconds(2501), out var reset));
        Assert.Equal(GamepadStateMessage.Neutral, reset);
    }

    [Theory]
    [InlineData(-1.5f, short.MinValue)]
    [InlineData(-1.0f, short.MinValue)]
    [InlineData(0.0f, (short)0)]
    [InlineData(1.0f, short.MaxValue)]
    [InlineData(1.5f, short.MaxValue)]
    [InlineData(float.NaN, (short)0)]
    public void FloatAxisToInt16_HandlesExtremesAndNaNWithoutOverflow(float input, short expected)
    {
        Assert.Equal(expected, GamepadWatchdog.FloatAxisToInt16(input));
    }
}
