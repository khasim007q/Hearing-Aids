using HearingAids.Core.Protocol;

namespace HearingAids.Core.Controller;

/// <summary>
/// Tracks gamepad and heartbeat liveness and immediately neutralizes all Xbox controller
/// inputs when the USB link goes silent for longer than the configured timeout (1.5 s).
/// </summary>
public sealed class GamepadWatchdog
{
    private readonly TimeSpan _timeout;
    private readonly object _gate = new();

    private DateTimeOffset _lastActivityUtc = DateTimeOffset.MinValue;
    private bool _hasNonNeutralInput;
    private GamepadStateMessage _lastState = GamepadStateMessage.Neutral;

    public GamepadWatchdog(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        _timeout = timeout;
    }

    public GamepadStateMessage LastState
    {
        get { lock (_gate) return _lastState; }
    }

    public void OnGamepadPacket(GamepadStateMessage state, DateTimeOffset nowUtc)
    {
        lock (_gate)
        {
            _lastActivityUtc = nowUtc;
            _lastState = state;
            _hasNonNeutralInput = state != GamepadStateMessage.Neutral;
        }
    }

    public void OnHeartbeat(DateTimeOffset nowUtc)
    {
        lock (_gate)
        {
            _lastActivityUtc = nowUtc;
        }
    }

    public bool CheckTimeout(DateTimeOffset nowUtc, out GamepadStateMessage neutralReset)
    {
        lock (_gate)
        {
            if (!_hasNonNeutralInput || _lastActivityUtc == DateTimeOffset.MinValue)
            {
                neutralReset = GamepadStateMessage.Neutral;
                return false;
            }

            if (nowUtc - _lastActivityUtc <= _timeout)
            {
                neutralReset = GamepadStateMessage.Neutral;
                return false;
            }

            _hasNonNeutralInput = false;
            _lastState = GamepadStateMessage.Neutral;
            neutralReset = GamepadStateMessage.Neutral;
            return true;
        }
    }

    public GamepadStateMessage ForceNeutral()
    {
        lock (_gate)
        {
            _hasNonNeutralInput = false;
            _lastState = GamepadStateMessage.Neutral;
            return GamepadStateMessage.Neutral;
        }
    }

    public static short FloatAxisToInt16(float axisValue)
    {
        if (!float.IsFinite(axisValue)) return 0;
        float clamped = Math.Clamp(axisValue, -1.0f, 1.0f);
        if (clamped <= -1.0f) return short.MinValue;
        if (clamped >= 1.0f) return short.MaxValue;
        return clamped < 0f
            ? (short)MathF.Round(clamped * 32768f)
            : (short)MathF.Round(clamped * 32767f);
    }
}
