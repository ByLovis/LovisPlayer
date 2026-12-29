namespace LovisPlayer.Desktop;

// Use the existing playback clock. Pointer movement updates only the deadline,
// without restarting a dispatcher timer for every mouse packet.
internal sealed class HudIdle
{
    private const double WakeDistance = 12;
    private Point? _anchor;
    private double _deadline;
    private bool _outside, _inactive, _held;

    internal bool KeyboardNavigation { get; set; }
    internal double Remaining(double now) => _deadline - now;

    // WPF can report a move when the hit target changes under a stationary
    // pointer. Measure net travel in DIPs so slow motion counts but jitter
    // cannot add up to a wake-up or keep extending a visible HUD's lifetime.
    internal void Anchor(Point? position) => _anchor = position;

    internal bool Moved(Point position)
    {
        if (_anchor is not Point start)
        {
            _anchor = position;
            return false;
        }
        if ((position - start).LengthSquared < WakeDistance * WakeDistance) return false;
        _anchor = position;
        KeyboardNavigation = false;
        return true;
    }

    internal void Restart(double now)
    {
        _held = false;
        _deadline = now + (_outside || _inactive ? 2 : 3);
    }

    internal void SetOutside(bool outside, double now)
    {
        if (_outside == outside) return;
        _outside = outside;
        if (outside) _anchor = null;
        Restart(now);
    }

    internal void SetInactive(bool inactive, double now)
    {
        if (_inactive == inactive) return;
        _inactive = inactive;
        if (inactive) KeyboardNavigation = false;
        Restart(now);
    }

    internal bool ShouldHide(double now, bool interacting, bool controlFocused = false)
    {
        // Window activation can restore keyboard focus to the last button.
        // Only deliberate keyboard navigation should keep the toolbar open.
        if (interacting || (KeyboardNavigation && controlFocused))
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
        _ui.MouseEnter += (_, e) =>
        {
            _hudIdle.SetOutside(false, Now);
            _hudIdle.Anchor(e.GetPosition(_ui));
        };
        _ui.MouseLeave += (_, _) => _hudIdle.SetOutside(true, Now);
        _ui.PreviewMouseDown += (_, _) => _hudIdle.KeyboardNavigation = false;
        _ui.PreviewMouseWheel += (_, _) => _hudIdle.KeyboardNavigation = false;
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

    internal void MoveHudPointer(Point position)
    {
        if (!_pinned && _hudIdle.Moved(position)) Reveal();
    }

    private static bool Hovered(FrameworkElement control) =>
        control.IsMouseOver && control.IsVisible && new Rect(control.RenderSize).Contains(Mouse.GetPosition(control));

    private void UpdateHudVisibility()
    {
        if (_closing || _loading || _error || _pinned || !_ui.Bottom.IsVisible) return;
        bool controlFocused = _ui.Bottom.IsKeyboardFocusWithin || _ui.TitleArea.IsKeyboardFocusWithin ||
            _ui.Skip.IsKeyboardFocusWithin;
        // A native move/resize or focus transfer may swallow MouseUp or
        // MouseLeave. Confirm that the physical interaction still exists.
        bool interacting = _panel != null || _prompt != null || _dragging || _ui.Volume.IsScrubbing ||
            (_pressed != PressArea.None && Mouse.LeftButton == MouseButtonState.Pressed) ||
            Hovered(_ui.Bottom) || Hovered(_ui.BackGlass) || Hovered(_ui.WindowActions) || Hovered(_ui.Skip);
        double now = Now;
        if (!_hudIdle.ShouldHide(now, interacting, controlFocused))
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
        _hudIdle.Anchor(_ui.IsMouseOver ? Mouse.GetPosition(_ui) : null);
        if (controlFocused && _ui.IsActive) _ui.Surface.Focus();
        _ui.TopBar.Visibility = _ui.Bottom.Visibility = Visibility.Collapsed;
        _ui.Cursor = Cursors.None;
    }
}
