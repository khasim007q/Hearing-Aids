using HearingAids.Core.Controller;
using HearingAids.Core.Protocol;
using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Targets;
using Nefarius.ViGEm.Client.Targets.Xbox360;

namespace HearingAids.Windows.Services;

/// <summary>
/// Manages the ViGEmBus virtual Xbox 360 controller and forwards XInput rumble
/// feedback back to the iPhone's Xbox wireless controller via RUMBLE_STATE packets.
/// </summary>
public sealed class VigemGamepadHost : IDisposable
{
    private readonly object _gate = new();
    private ViGEmClient? _client;
    private IXbox360Controller? _controller;
    private byte _lastLarge;
    private byte _lastSmall;
    private bool _connected;

    public event Action<RumbleStateMessage>? RumbleChanged;

    public bool IsDriverAvailable { get; private set; }
    public string StatusMessage { get; private set; } = "Not initialized";

    public bool TryStart()
    {
        lock (_gate)
        {
            if (_connected) return true;
            try
            {
                _client = new ViGEmClient();
                _controller = _client.CreateXbox360Controller();
                _controller.AutoSubmitReport = false;
                _controller.FeedbackReceived += OnFeedbackReceived;
                _controller.Connect();
                _connected = true;
                IsDriverAvailable = true;
                StatusMessage = "Virtual Xbox 360 Controller Active";
                ResetToNeutralLocked();
                return true;
            }
            catch (Exception ex)
            {
                IsDriverAvailable = false;
                StatusMessage = $"ViGEmBus unavailable: {ex.Message}";
                StopLocked();
                return false;
            }
        }
    }

    public void ApplyState(GamepadStateMessage state)
    {
        lock (_gate)
        {
            if (!_connected || _controller is null) return;
            ApplyStateLocked(state);
        }
    }

    public void ResetToNeutral()
    {
        lock (_gate)
        {
            if (!_connected || _controller is null) return;
            ResetToNeutralLocked();
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            StopLocked();
        }
    }

    private void OnFeedbackReceived(object? sender, Xbox360FeedbackReceivedEventArgs e)
    {
        bool changed;
        lock (_gate)
        {
            changed = e.LargeMotor != _lastLarge || e.SmallMotor != _lastSmall;
            _lastLarge = e.LargeMotor;
            _lastSmall = e.SmallMotor;
        }

        if (changed)
            RumbleChanged?.Invoke(new RumbleStateMessage(e.LargeMotor, e.SmallMotor, 0));
    }

    private void ResetToNeutralLocked()
    {
        ApplyStateLocked(GamepadStateMessage.Neutral);
        _lastLarge = 0;
        _lastSmall = 0;
    }

    private void ApplyStateLocked(GamepadStateMessage s)
    {
        if (_controller is null) return;

        var b = s.Buttons;
        _controller.SetButtonState(Xbox360Button.Up, b.HasFlag(GamepadButtons.DPadUp));
        _controller.SetButtonState(Xbox360Button.Down, b.HasFlag(GamepadButtons.DPadDown));
        _controller.SetButtonState(Xbox360Button.Left, b.HasFlag(GamepadButtons.DPadLeft));
        _controller.SetButtonState(Xbox360Button.Right, b.HasFlag(GamepadButtons.DPadRight));
        _controller.SetButtonState(Xbox360Button.Start, b.HasFlag(GamepadButtons.Start));
        _controller.SetButtonState(Xbox360Button.Back, b.HasFlag(GamepadButtons.Back));
        _controller.SetButtonState(Xbox360Button.LeftThumb, b.HasFlag(GamepadButtons.LeftThumb));
        _controller.SetButtonState(Xbox360Button.RightThumb, b.HasFlag(GamepadButtons.RightThumb));
        _controller.SetButtonState(Xbox360Button.LeftShoulder, b.HasFlag(GamepadButtons.LeftShoulder));
        _controller.SetButtonState(Xbox360Button.RightShoulder, b.HasFlag(GamepadButtons.RightShoulder));
        _controller.SetButtonState(Xbox360Button.Guide, b.HasFlag(GamepadButtons.Guide));
        _controller.SetButtonState(Xbox360Button.A, b.HasFlag(GamepadButtons.A));
        _controller.SetButtonState(Xbox360Button.B, b.HasFlag(GamepadButtons.B));
        _controller.SetButtonState(Xbox360Button.X, b.HasFlag(GamepadButtons.X));
        _controller.SetButtonState(Xbox360Button.Y, b.HasFlag(GamepadButtons.Y));

        _controller.SetSliderValue(Xbox360Slider.LeftTrigger, s.LeftTrigger);
        _controller.SetSliderValue(Xbox360Slider.RightTrigger, s.RightTrigger);

        _controller.SetAxisValue(Xbox360Axis.LeftThumbX, s.LeftThumbX);
        _controller.SetAxisValue(Xbox360Axis.LeftThumbY, s.LeftThumbY);
        _controller.SetAxisValue(Xbox360Axis.RightThumbX, s.RightThumbX);
        _controller.SetAxisValue(Xbox360Axis.RightThumbY, s.RightThumbY);

        _controller.SubmitReport();
    }

    private void StopLocked()
    {
        if (_controller is not null)
        {
            try
            {
                if (_connected)
                {
                    ResetToNeutralLocked();
                    _controller.Disconnect();
                }
            }
            catch { }
            _controller.FeedbackReceived -= OnFeedbackReceived;
            _controller = null;
        }

        _connected = false;
        try { _client?.Dispose(); } catch { }
        _client = null;
    }

    public void Dispose() => Stop();
}
