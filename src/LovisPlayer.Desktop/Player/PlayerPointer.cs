using System.Runtime.InteropServices;
using System.Windows.Controls.Primitives;

namespace LovisPlayer.Desktop;

internal sealed partial class PlayerWindow
{
    private enum PressArea { None, Video, Title, Blank }

    private PressArea _pressed, _previousTap;
    private Point _down;
    private bool _activationPress, _focusOnly;
    private double _pressedAt;

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    internal static TimeSpan DoubleClickWindow => TimeSpan.FromMilliseconds(GetDoubleClickTime());

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    private void ObserveActivation(int message, nint wParam, nint lParam)
    {
        const int wmMouseActivate = 0x0021, wmActivate = 0x0006, wmCancelMode = 0x001F, wmLeftUp = 0x0202;
        if (message == wmMouseActivate)
        {
            // By PreviewMouseDown the overlay is already active. Remember the previous
            // foreground HWND now, allowing normal button, resize and drag behaviour.
            StartMouseActivation(GetForegroundWindow(), lParam);
        }
        else if (message == wmCancelMode ||
            (message == wmActivate && ((long)wParam & 0xffff) == 0 && !InPlayer(lParam)))
        {
            CancelSurfacePress();
        }
        else if (message == wmLeftUp)
            _activationPress = false;
    }

    private bool InPlayer(nint window) => window != 0 && (window == _hwnd || window == _overlayHwnd);

    internal void StartMouseActivation(nint foreground, nint hitAndButton)
    {
        const int client = 1, leftDown = 0x0201, leftDoubleClick = 0x0203;
        int hit = (int)((long)hitAndButton & 0xffff);
        int button = (int)(((long)hitAndButton >> 16) & 0xffff);
        if (!InPlayer(foreground))
        {
            CancelSurfacePress();
            _activationPress = hit == client && button is leftDown or leftDoubleClick;
        }
    }

    private void WireSurface()
    {
        _click.Tick += (_, _) => { CancelSurfacePress(); TogglePause(); };
        _ui.PreviewMouseLeftButtonDown += (_, e) =>
        {
            // A selector may be closing its popup via an outside click. Leave
            // that entire gesture to the control that owns mouse capture.
            if (Mouse.Captured != null) { CancelSurfacePress(); return; }
            if (!BeginSurfacePress(e.GetPosition(_ui), e.ClickCount)) return;
            // At the very edge a pinned drag may leave the client before the
            // six-DIP threshold. Hold this press until release or DragMove.
            if (_pinned && _pressed == PressArea.Video) _ui.Surface.CaptureMouse();
            e.Handled = true;
        };
        _ui.PreviewMouseMove += (_, e) =>
        {
            var position = e.GetPosition(_ui);
            MoveHudPointer(position);
            if (_pressed != PressArea.None && e.LeftButton == MouseButtonState.Pressed &&
                BeginSurfaceDrag(position) && Mouse.LeftButton == MouseButtonState.Pressed)
                DragMove();
        };
        _ui.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (EndSurfacePress(e.GetPosition(_ui))) e.Handled = true;
        };
        _ui.MouseLeave += (_, _) => { if (!_ui.Surface.IsMouseCaptured) _pressed = PressArea.None; };
        _ui.Surface.LostMouseCapture += (_, _) =>
        {
            if (_pinned && _pressed != PressArea.None) CancelSurfacePress();
        };
        // A pointer click should not leave a toolbar button as the keyboard target.
        // Do not interfere with Tab navigation, open selectors or text entry.
        _ui.AddHandler(Mouse.MouseUpEvent, new MouseButtonEventHandler((_, e) =>
        {
            if (e.ChangedButton == MouseButton.Left && !_closing && _ui.IsActive &&
                Keyboard.FocusedElement is Button button && _ui.IsAncestorOf(button))
                _ui.Surface.Focus();
        }), handledEventsToo: true);
        _ui.Surface.MouseRightButtonUp += (_, _) => PanelFor("options");
    }

    private PressArea AreaAt(Point point)
    {
        if (_ui.InputHitTest(point) is not DependencyObject source) return PressArea.None;
        for (var node = source; node != null; node = node is Visual ?
            VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
        {
            if (node is ButtonBase or Slider or ComboBox or TextBoxBase ||
                node == _ui.Drawer || node == _ui.Skip || node == _ui.Status)
                return PressArea.None;
            if (node == _ui.TitleArea) return PressArea.Title;
        }
        if (_pinned) return PressArea.Video;
        // Classify by geometry, not by transparency. The hit areas stay stable
        // when the HUD fades out or a click itself reveals it.
        // Include the transport's fading margin without losing the middle of a
        // short video to the gradients at either end.
        double footer = Math.Max(_ui.Bottom.Height + _ui.Bottom.Margin.Bottom,
            Math.Min(_ui.TransportShade.Height, _ui.ActualHeight * .4));
        if (point.Y < _ui.TopBar.Height || point.Y >= _ui.ActualHeight - footer) return PressArea.Blank;
        return PressArea.Video;
    }

    private void CancelSurfacePress()
    {
        _click.Stop();
        _pressed = _previousTap = PressArea.None;
        _activationPress = _focusOnly = false;
        if (_ui.Surface.IsMouseCaptured) _ui.Surface.ReleaseMouseCapture();
    }

    internal bool BeginSurfacePress(Point point, int clicks)
    {
        var area = AreaAt(point);
        bool focusOnly = _activationPress && !_pinned;
        bool pair = !_pinned && clicks >= 2 && clicks % 2 == 0 && _previousTap == area;
        CancelSurfacePress();
        if (_closing || area == PressArea.None) return false;
        Reveal();
        if (_ui.IsActive && !_ui.Surface.IsKeyboardFocused) _ui.Surface.Focus();
        _down = point;
        _pressedAt = Now;
        if (focusOnly)
        {
            _pressed = area;
            _focusOnly = true;
        }
        else if (_panel != null)
        {
            ClosePanel();
            _pressed = PressArea.Blank;
        }
        else if (pair && area == PressArea.Video)
            ToggleFullScreen();
        else if (pair && area == PressArea.Title)
            Maximize();
        else
            _pressed = area;
        return true;
    }

    // Crossing the drag threshold consumes the press even in fullscreen mode.
    // Never start a move from a stray mouse move or a press on another control.
    internal bool BeginSurfaceDrag(Point point)
    {
        if (_pressed == PressArea.None || (point - _down).LengthSquared < 36) return false;
        CancelSurfacePress();
        return !_fullscreen && !_closing && !_dragging && WindowState == WindowState.Normal;
    }

    internal bool EndSurfacePress(Point point)
    {
        var area = _pressed;
        _pressed = PressArea.None;
        if (_ui.Surface.IsMouseCaptured) _ui.Surface.ReleaseMouseCapture();
        if (area == PressArea.None) return false;
        if ((point - _down).LengthSquared < 36 && AreaAt(point) == area)
        {
            _previousTap = area;
            if (area == PressArea.Video && !_focusOnly && !_dragging && !_loading && !_error && !_closing)
            {
                if (_pinned)
                {
                    TogglePause();
                    return true;
                }
                // Use the same double-click window as WPF. Count time already
                // spent holding the pointer so a long press adds no extra wait.
                _click.Interval = TimeSpan.FromSeconds(Math.Max(.001, DoubleClickWindow.TotalSeconds - (Now - _pressedAt)));
                _click.Start();
            }
        }
        return true;
    }
}
