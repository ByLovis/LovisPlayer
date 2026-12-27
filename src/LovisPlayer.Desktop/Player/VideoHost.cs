using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace LovisPlayer.Desktop;

/// <summary>Give mpv a real HWND. WPF never copies the HDR swapchain to an 8-bit bitmap.</summary>
internal sealed class VideoHost : HwndHost
{
    private nint _owner;

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        _owner = hwndParent.Handle;
        // SS_BLACKRECT uses the system window-frame color, which can be gray.
        // An empty text control accepts our black WM_CTLCOLORSTATIC brush instead.
        const uint styles = 0x40000000 | 0x10000000 | 0x04000000 | 0x02000000;
        nint child = CreateWindowEx(0, "STATIC", "", styles, 0, 0, 32, 32, hwndParent.Handle, 0, 0, 0);
        if (child == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return new HandleRef(this, child);
    }

    protected override void DestroyWindowCore(HandleRef hwnd) => DestroyWindow(hwnd.Handle);

    internal nint IdleBrush(int message, nint child, ref bool handled)
    {
        const int wmCtlColorStatic = 0x0138, blackBrush = 4;
        if (message != wmCtlColorStatic || child == 0 || child != Handle) return 0;
        // A stock object is owned by Windows and never needs to be released.
        var brush = GetStockObject(blackBrush);
        handled = brush != 0;
        return brush;
    }

    internal const int NcHitTest = 0x0084;

    internal static bool IsResizeHit(nint owner, nint location)
    {
        const int htLeft = 10, htBottomRight = 17;
        return (int)SendMessage(owner, NcHitTest, 0, location) is >= htLeft and <= htBottomRight;
    }

    // The host is the sole child and fills the entire client. WPF layout can
    // reenter before WM_SIZE and can stay constrained to rcWork when zoomed.
    // Neither a stale layout nor DIP rounding should resize mpv a second time.
    protected override void OnWindowPositionChanged(Rect rcBoundingBox)
    {
        if (TryGetClient(out var client)) FitVideo(client);
    }

    private bool TryGetClient(out PixelRect area)
    {
        area = default;
        var origin = new System.Drawing.Point();
        if (_owner == 0 || IsIconic(_owner) || !GetClientRect(_owner, out var local) ||
            local.Right <= 0 || local.Bottom <= 0 || !ClientToScreen(_owner, ref origin)) return false;
        area = new(origin.X, origin.Y, origin.X + local.Right, origin.Y + local.Bottom);
        return true;
    }

    private void FitVideo(PixelRect client)
    {
        // WPF may preserve the child's old screen origin during a simultaneous
        // move and resize. Explicitly anchor at (0, 0) in parent coordinates.
        if (Handle != 0 && PixelRect.GetWindowRect(Handle, out var video) && video != client)
            client.Apply(Handle, redraw: true, child: true);
    }

    internal bool PositionControls(nint overlay)
    {
        if (overlay == 0 || !TryGetClient(out var client)) return false;
        // Resize the native parent first so mpv can redraw while the layered HUD is updating.
        FitVideo(client);
        if (PixelRect.GetWindowRect(overlay, out var current) && current == client) return false;
        return client.Apply(overlay);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint exStyle, string className, string title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("gdi32.dll")] private static extern nint GetStockObject(int objectType);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern nint SendMessage(nint hwnd, int msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out PixelRect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref System.Drawing.Point point);
}
