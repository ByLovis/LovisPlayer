namespace LovisPlayer.Desktop;

// Use the existing playback clock. Pointer movement updates only the deadline,
// without restarting a dispatcher timer for every mouse packet.
internal sealed class HudIdle
{
    private double _deadline;
    private bool _outside, _inactive, _held;

    internal double Remaining(double now) => _deadline - now;

    internal void Restart(double now)
    {
        _held = false;
        _deadline = now + (_outside || _inactive ? 2 : 3);
    }

    internal void SetOutside(bool outside, double now)
    {
        if (_outside == outside) return;
        _outside = outside;
        Restart(now);
    }

    internal void SetInactive(bool inactive, double now)
    {
        if (_inactive == inactive) return;
        _inactive = inactive;
        Restart(now);
    }

    internal bool ShouldHide(double now, bool interacting)
    {
        if (interacting)
        {
            _held = true;
            return false;
        }
        if (_held) Restart(now);
        return now >= _deadline;
    }
}

internal sealed partial class PlayerWindow
{
    private readonly HudIdle _hudIdle = new();
    private readonly DispatcherTimer _hudFinish = new(DispatcherPriority.Input);

    private void WireHudVisibility()
    {
        _hudFinish.Tick += (_, _) =>
        {
            _hudFinish.Stop();
            UpdateHudVisibility();
        };
        _ui.SizeChanged += (_, _) => _hudIdle.Restart(Now);
        _ui.Volume.Released += () => _hudIdle.Restart(Now);
        _ui.Timeline.Released += () => _hudIdle.Restart(Now);
        _ui.MouseEnter += (_, _) => _hudIdle.SetOutside(false, Now);
        _ui.MouseLeave += (_, _) => _hudIdle.SetOutside(true, Now);
        Activated += PlayerFocusChanged;
        Deactivated += PlayerFocusChanged;
        _ui.Activated += PlayerFocusChanged;
        _ui.Deactivated += PlayerFocusChanged;
    }

    private void PlayerFocusChanged(object? sender, EventArgs e)
    {
        if (_closing) return;
        // Treat activation transfers between the native video and the owned
        // controls as one player. Do not wake an already hidden HUD on focus.
        Dispatcher.InvokeAsync(() =>
        {
            if (_closing) return;
            _hudIdle.SetInactive(!IsActive && !_ui.IsActive, Now);
            if (_pinned) UpdatePinVisibility();
        }, DispatcherPriority.Input);
    }

    internal void Reveal()
    {
        _hudIdle.Restart(Now);
        if (_ui.Cursor != Cursors.Arrow) _ui.Cursor = Cursors.Arrow;
        if (_pinned || _ui.Bottom.Visibility == Visibility.Visible) return;
        _ui.TopBar.Visibility = _ui.Bottom.Visibility = Visibility.Visible;
        RefreshTransport();
    }

    private void UpdateHudVisibility()
    {
        if (_closing || _loading || _error || _pinned || !_ui.Bottom.IsVisible) return;
        bool interacting = _panel != null || _prompt != null || _dragging || _ui.Volume.IsScrubbing ||
            _pressed != PressArea.None || _ui.Bottom.IsKeyboardFocusWithin || _ui.TitleArea.IsKeyboardFocusWithin ||
            _ui.Skip.IsKeyboardFocusWithin || _ui.Bottom.IsMouseOver || _ui.BackGlass.IsMouseOver ||
            _ui.WindowActions.IsMouseOver || _ui.Skip.IsMouseOver;
        double now = Now;
        if (!_hudIdle.ShouldHide(now, interacting))
        {
            // Schedule one precise wake-up only when less than two ordinary
            // playback ticks remain. Recheck all guards if the mouse moved.
            double remaining = _hudIdle.Remaining(now);
            if (!interacting && !_hudFinish.IsEnabled && remaining is > 0 and <= .24)
            {
                _hudFinish.Interval = TimeSpan.FromMilliseconds(Math.Ceiling(remaining * 1000));
                _hudFinish.Start();
            }
            return;
        }
        _hudFinish.Stop();
        _ui.TopBar.Visibility = _ui.Bottom.Visibility = Visibility.Collapsed;
        _ui.Cursor = Cursors.None;
    }
}
