using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Shell;

namespace LovisPlayer.Desktop.Controls;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
{
    internal int Width => Right - Left;
    internal int Height => Bottom - Top;

    internal PixelRect Fit(double aspect)
    {
        if (Width <= 0 || Height <= 0 || !double.IsFinite(aspect) || aspect <= 0) return this;
        // A size chosen by dragging its longer dimension may already be the
        // closest whole-pixel match. Re-fitting it must not shave off a pixel.
        if (aspect >= 1 ? Math.Round(Width / aspect) == Height : Math.Round(Height * aspect) == Width)
            return this;
        int width = Math.Max(1, (int)Math.Round(Math.Min(Width, Height * aspect)));
        int height = Math.Max(1, (int)Math.Round(Math.Min(Height, Width / aspect)));
        return new PixelRect(0, 0, width, height).CenterIn(this);
    }

    // Fit each new video into the last chosen room. Only the centre follows a move.
    internal PixelRect FitPinned(double aspect, PixelRect current, PixelRect? work, int minimum = 0)
    {
        // A narrow portrait room can leave too little height for the next film.
        // Expand the temporary envelope first, before WPF clamps just one axis.
        var room = this;
        if (minimum > 0 && double.IsFinite(aspect) && aspect > 0)
        {
            int width = Math.Max(Width, (int)Math.Round(minimum * Math.Max(1, aspect)));
            int height = Math.Max(Height, (int)Math.Round(minimum * Math.Max(1, 1 / aspect)));
            room = new(0, 0, width, height);
        }
        if (work is { } limit) room = room.CenterIn(limit);
        return room.Fit(aspect).Around(current, work);
    }

    internal PixelRect Around(PixelRect current, PixelRect? work)
    {
        int width = Math.Min(Width, work?.Width ?? Width);
        int height = Math.Min(Height, work?.Height ?? Height);
        int x = current.Left + (current.Width - width) / 2;
        int y = current.Top + (current.Height - height) / 2;
        if (work is { } bounds)
        {
            x = Math.Clamp(x, bounds.Left, bounds.Right - width);
            y = Math.Clamp(y, bounds.Top, bounds.Bottom - height);
        }
        return new(x, y, x + width, y + height);
    }

    internal PixelRect CenterIn(PixelRect work)
    {
        int w = Math.Min(Width, work.Width), h = Math.Min(Height, work.Height);
        int x = work.Left + (work.Width - w) / 2, y = work.Top + (work.Height - h) / 2;
        return new(x, y, x + w, y + h);
    }

    internal bool Apply(nint hwnd, bool redraw = false, bool child = false)
    {
        const uint noZOrder = 4, noActivate = 0x10, noCopyBits = 0x100, noSendChanging = 0x400;
        // Bypass HwndHost's last managed layout only for the video child.
        return SetWindowPos(hwnd, 0, child ? 0 : Left, child ? 0 : Top, Width, Height,
            noActivate | noZOrder | (redraw ? noCopyBits : 0) | (child ? noSendChanging : 0));
    }

    [DllImport("user32.dll")] internal static extern bool GetWindowRect(nint hwnd, out PixelRect rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
}

/// <summary>
/// WindowChrome removes the non-client frame. A maximized window must therefore
/// occupy rcWork itself, without the invisible resize margins Windows normally add.
/// Fullscreen uses the complete monitor and keeps the original restore placement.
/// </summary>
internal sealed class WindowBounds
{
    private const int PinnedMinimum = 48;
    private const uint NoSize = 1, NoMove = 2, Nearest = 2;
    private readonly Window _owner;
    private readonly Size _minimum;
    private nint _hwnd, _monitor;
    private PixelRect _restore;
    private bool _pending, _wasOnScreen;
    private Size? _pinRoom;
    private Size _beforePinSize;
    private PixelRect _pinOrigin, _beforePin, _automaticPin;
    private double _pinAspect;
    private bool _sizingPin, _pinFitPending;
    internal bool FullScreen { get; private set; }

    internal WindowBounds(Window owner)
    {
        _owner = owner;
        _minimum = new(owner.MinWidth, owner.MinHeight);
        LimitMinimum(owner, _minimum, SystemParameters.WorkArea.Size);
    }

    // A 1080p desktop at 200% can have less than 500 DIP of usable height.
    // A larger WPF minimum would keep arranging the footer below the visible area.
    internal static void LimitMinimum(Window window, Size preferred, Size work)
    {
        double w = Math.Min(preferred.Width, work.Width), h = Math.Min(preferred.Height, work.Height);
        if (window.MinWidth != w) window.MinWidth = w;
        if (window.MinHeight != h) window.MinHeight = h;
    }

    internal void Attach(nint hwnd)
    {
        _hwnd = hwnd;
        TrackCorners(_owner, hwnd, () => FullScreen);
        HwndSource.FromHwnd(hwnd)?.AddHook(WindowMessage);
        CorrectBounds();
    }

    internal static void SuppressSystemFrame(nint hwnd)
    {
        // WindowChrome owns the native region. Avoid another DWM radius
        // or a bright border over it, including on a restored video window.
        const int cornerPreference = 33, doNotRound = 1, borderColor = 34, none = -2;
        DwmSetWindowAttribute(hwnd, cornerPreference, doNotRound, sizeof(int));
        DwmSetWindowAttribute(hwnd, borderColor, none, sizeof(int));
    }

    internal static void TrackCorners(Window window, nint hwnd, Func<bool>? fullScreen = null)
    {
        SuppressSystemFrame(hwnd);
        // Initial placement and DPI changes can leave a zero-glass WindowChrome
        // without a region. Check the actual HWND after WPF has arranged it.
        void Sync(bool force = false)
        {
            if (IsIconic(hwnd) || fullScreen?.Invoke() == true || IsZoomed(hwnd) ||
                !PixelRect.GetWindowRect(hwnd, out var bounds) || bounds.Width < 1 || bounds.Height < 1) return;
            const int complexRegion = 3;
            if (!force && GetWindowRgnBox(hwnd, out var region) == complexRegion &&
                region.Width == bounds.Width && region.Height == bounds.Height) return;
            var dpi = VisualTreeHelper.GetDpi(window);
            int diameter = (int)Math.Ceiling(2 * Corners.Window * dpi.DpiScaleX);
            var shape = CreateRoundRectRgn(0, 0, bounds.Width + 1, bounds.Height + 1, diameter, diameter);
            // The window takes ownership only when SetWindowRgn succeeds.
            if (shape != 0 && SetWindowRgn(hwnd, shape, true) == 0) DeleteObject(shape);
        }
        window.Loaded += (_, _) => Sync();
        window.SizeChanged += (_, _) => Sync();
        window.StateChanged += (_, _) => Sync();
        window.DpiChanged += (_, _) => Sync(force: true);
    }

    internal void SetPinned(bool enabled)
    {
        if (enabled)
        {
            if (!PixelRect.GetWindowRect(_hwnd, out _beforePin)) return;
            _automaticPin = _beforePin;
            _pinRoom = _beforePinSize = PinSize(_beforePin);
        }
        else if (_pinRoom != null)
        {
            // Capture the last committed centre before WPF restores the normal
            // minimum size. A small pin could otherwise grow away from its anchor.
            var target = UnpinnedBounds();
            _pinRoom = null;
            target.Apply(_hwnd, redraw: true);
        }
        _pinOrigin = default;
        _pinAspect = 0;
        _sizingPin = false;
        CorrectBounds();
    }

    // Store the preferred envelope in DIPs. A smaller monitor can temporarily
    // restrict it, without losing the user's choice or accumulating DPI rounding.
    private Size PinSize(PixelRect rect)
    {
        var dpi = VisualTreeHelper.GetDpi(_owner);
        return new(Math.Max(0, rect.Width) / dpi.DpiScaleX, Math.Max(0, rect.Height) / dpi.DpiScaleY);
    }

    private static PixelRect PinPixels(Size size, DpiScale dpi) =>
        new(0, 0, (int)Math.Round(size.Width * dpi.DpiScaleX), (int)Math.Round(size.Height * dpi.DpiScaleY));

    // Never move an intentionally off-screen window onto the desktop.
    private static PixelRect? WorkArea(PixelRect rect) =>
        TryMonitor(MonitorFromRect(in rect, 0), out var display) ? display.Work : null;

    internal void FitPinnedVideo(double aspect)
    {
        if (_pinRoom is not { } room || _pinOrigin.Width > 0 || !double.IsFinite(aspect) || aspect <= 0 ||
            !_pinFitPending && Math.Abs(aspect - _pinAspect) < .0001 ||
            !PixelRect.GetWindowRect(_hwnd, out var current)) return;
        var dpi = VisualTreeHelper.GetDpi(_owner);
        var maximum = PinPixels(room, dpi);
        if (maximum.Width <= 0 || maximum.Height <= 0) maximum = current;
        int minimum = (int)Math.Ceiling(PinnedMinimum * dpi.DpiScaleX);
        var target = maximum.FitPinned(aspect, current, WorkArea(current), minimum);
        if (target != current && !target.Apply(_hwnd, redraw: true)) return;
        // Changes in video aspect alone must round-trip to the exact original
        // placement, even if fitting an odd-sized rectangle lost half a pixel.
        if (current == _automaticPin) _automaticPin = target;
        _pinAspect = aspect;
        _pinFitPending = false;
    }

    private bool SizePinned(int edge, nint lParam)
    {
        if (edge is < 1 or > 8) return false;
        if (_pinOrigin.Width <= 0 && !PixelRect.GetWindowRect(_hwnd, out _pinOrigin)) return false;
        var proposed = Marshal.PtrToStructure<PixelRect>(lParam);
        double aspect = _pinAspect > 0 ? _pinAspect : (double)_pinOrigin.Width / _pinOrigin.Height;
        int minimum = (int)Math.Ceiling(96 * VisualTreeHelper.GetDpi(_owner).DpiScaleX);
        var target = _pinOrigin.ResizePinned(proposed, edge, aspect, minimum, WorkArea(_pinOrigin));
        Marshal.StructureToPtr(target, lParam, false);
        _sizingPin = true;
        return true;
    }

    private void EndPinDrag()
    {
        // Take the committed rectangle, not the last WM_SIZING proposal.
        // Esc can cancel a drag, and moving alone must not shrink the room.
        if (_sizingPin && PixelRect.GetWindowRect(_hwnd, out var current) &&
            (current.Width != _pinOrigin.Width || current.Height != _pinOrigin.Height))
            _pinRoom = PinSize(current);
        _sizingPin = false;
        _pinOrigin = default;
    }

    private PixelRect UnpinnedBounds()
    {
        if (IsIconic(_hwnd) || !PixelRect.GetWindowRect(_hwnd, out var current)) return _beforePin;
        var size = PinPixels(_beforePinSize, VisualTreeHelper.GetDpi(_owner));
        var work = WorkArea(current);
        if (current == _automaticPin && size.Width == _beforePin.Width && size.Height == _beforePin.Height &&
            (work == null || MonitorFromRect(in _beforePin, 0) != 0)) return _beforePin;
        if (work == null && MonitorFromRect(in _beforePin, 0) != 0 &&
            TryMonitor(MonitorFromWindow(_hwnd, Nearest), out var nearest)) work = nearest.Work;
        return size.Around(current, work);
    }

    internal void ToggleFullScreen()
    {
        if (_hwnd == 0 || IsIconic(_hwnd) || !TryMonitor(MonitorFromWindow(_hwnd, Nearest), out var display)) return;
        if (!FullScreen)
        {
            if (!PixelRect.GetWindowRect(_hwnd, out _restore)) return;
            _wasOnScreen = MonitorFromRect(in _restore, 0) != 0;
        }
        else if (_wasOnScreen && MonitorFromRect(in _restore, 0) == 0)
        {
            // A monitor was disconnected during playback.
            _restore = _restore.CenterIn(display.Work);
        }
        // Keep WS_MAXIMIZE intact. Do not change width and height separately.
        FullScreen = !FullScreen;
        var target = FullScreen ? display.Screen : IsZoomed(_hwnd) ? display.Work : _restore;
        var chrome = WindowChrome.GetWindowChrome(_owner);
        chrome.CornerRadius = FullScreen ? default : Corners.ChromeRadius;
        if (!target.Apply(_hwnd, redraw: true))
        {
            FullScreen = !FullScreen;
            chrome.CornerRadius = FullScreen ? default : Corners.ChromeRadius;
        }
        ClearFullScreenClip();
    }

    private void ClearFullScreenClip()
    {
        // WindowChrome re-applies the work area as an HWND region on restore
        // and DWM changes, even if the client already covers the entire monitor.
        if (FullScreen && GetWindowRgnBox(_hwnd, out _) != 0)
            SetWindowRgn(_hwnd, 0, true);
    }

    private void CorrectBounds()
    {
        _pending = false;
        if (_hwnd == 0 || IsIconic(_hwnd)) return;
        _monitor = MonitorFromWindow(_hwnd, Nearest);
        if (!TryMonitor(_monitor, out var display)) return;
        var dpi = VisualTreeHelper.GetDpi(_owner);
        _pinFitPending = _pinRoom.HasValue;
        var minimum = _pinRoom.HasValue ? new Size(PinnedMinimum, PinnedMinimum) : _minimum;
        LimitMinimum(_owner, minimum, new(display.Work.Width / dpi.DpiScaleX, display.Work.Height / dpi.DpiScaleY));
        // Shell placement can bypass SC_MAXIMIZE. Restore after WM_SIZE has
        // finished so the pin keeps its grips and its separate restore bounds.
        if (_pinRoom.HasValue && _owner.WindowState == WindowState.Maximized)
        {
            _owner.WindowState = WindowState.Normal;
            return;
        }
        if ((!FullScreen && !IsZoomed(_hwnd)) || !PixelRect.GetWindowRect(_hwnd, out var current)) return;
        var target = FullScreen ? display.Screen : display.Work;
        if (current != target) target.Apply(_hwnd, redraw: true);
        ClearFullScreenClip();
    }

    private nint WindowMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int getMinMax = 0x0024, positionChanging = 0x0046, positionChanged = 0x0047;
        const int displayChange = 0x007E, dpiChange = 0x02E0, settingChange = 0x001A;
        const int compositionChanged = 0x031E, themeChanged = 0x031A, ncDestroy = 0x0082;
        const int enterSizeMove = 0x0231, sizing = 0x0214, exitSizeMove = 0x0232;
        switch (message)
        {
            case enterSizeMove when _pinRoom.HasValue:
                PixelRect.GetWindowRect(hwnd, out _pinOrigin);
                break;
            case sizing when _pinRoom.HasValue && lParam != 0 && SizePinned((int)wParam, lParam):
                handled = true;
                return 1;
            case exitSizeMove when _pinRoom.HasValue:
                EndPinDrag();
                break;
            case getMinMax when lParam != 0:
                if (TryMonitor(MonitorFromWindow(hwnd, Nearest), out var display))
                {
                    var limits = Marshal.PtrToStructure<Limits>(lParam);
                    var area = FullScreen ? display.Screen : display.Work;
                    limits.MaxPosition = new(area.Left - display.Screen.Left, area.Top - display.Screen.Top);
                    limits.MaxSize = new(area.Width, area.Height);
                    Marshal.StructureToPtr(limits, lParam, false);
                    // Let WPF enforce MinWidth and MinHeight as usual.
                }
                break;
            case positionChanging when lParam != 0 && (FullScreen || IsZoomed(hwnd)) && !IsIconic(hwnd):
                handled = ConstrainPosition(lParam);
                break;
            case positionChanged when lParam != 0 && !_pending:
                var flags = Marshal.PtrToStructure<WindowPos>(lParam).Flags;
                if (_pinRoom.HasValue && !_sizingPin && (flags & NoSize) == 0) _pinFitPending = true;
                if ((flags & NoMove) == 0 && _monitor != MonitorFromWindow(hwnd, Nearest) ||
                    (flags & NoSize) == 0 && (FullScreen || _pinRoom.HasValue) && IsZoomed(hwnd)) QueueCorrection();
                break;
            case displayChange or dpiChange or settingChange or compositionChanged or themeChanged:
                QueueCorrection();
                break;
            case ncDestroy:
                _hwnd = 0;
                break;
        }
        return 0;
    }

    private void QueueCorrection()
    {
        if (_pending) return;
        _pending = true;
        _owner.Dispatcher.InvokeAsync(CorrectBounds, DispatcherPriority.Render);
    }

    private bool ConstrainPosition(nint lParam)
    {
        var pos = Marshal.PtrToStructure<WindowPos>(lParam);
        if ((pos.Flags & (NoMove | NoSize)) == (NoMove | NoSize) ||
            !PixelRect.GetWindowRect(_hwnd, out var from)) return false;
        int x = (pos.Flags & NoMove) == 0 ? pos.X : from.Left;
        int y = (pos.Flags & NoMove) == 0 ? pos.Y : from.Top;
        int w = (pos.Flags & NoSize) == 0 ? pos.Width : from.Width;
        int h = (pos.Flags & NoSize) == 0 ? pos.Height : from.Height;
        var to = new PixelRect(x, y, x + w, y + h);
        if (w <= 0 || h <= 0 || !TryMonitor(MonitorFromRect(in to, Nearest), out var monitor)) return false;
        var target = FullScreen ? monitor.Screen : monitor.Work;
        pos.Flags &= ~(NoMove | NoSize);
        pos.X = target.Left;
        pos.Y = target.Top;
        pos.Width = target.Width;
        pos.Height = target.Height;
        Marshal.StructureToPtr(pos, lParam, false);
        return true;
    }

    private static bool TryMonitor(nint handle, out MonitorInfo info)
    {
        info = new() { Size = Marshal.SizeOf<MonitorInfo>() };
        return handle != 0 && GetMonitorInfo(handle, ref info);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public PixelRect Screen, Work; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPos { public nint Window, After; public int X, Y, Width, Height; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Limits { public System.Drawing.Point Reserved, MaxSize, MaxPosition, MinTrack, MaxTrack; }

    [DllImport("user32.dll")] private static extern bool IsZoomed(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern int GetWindowRgnBox(nint hwnd, out PixelRect rect);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(nint hwnd, nint region, bool redraw);
    [DllImport("gdi32.dll")] private static extern nint CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint handle);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern nint MonitorFromRect(in PixelRect rect, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, in int val, int size);
}
