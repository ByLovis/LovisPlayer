using System.Runtime.InteropServices;
using LovisPlayer.Desktop;

namespace LovisPlayer.UiTests;

// Exercise the host itself with a tiny memory bitmap. No screen capture, desktop DC,
// media frame or user window is involved. WM_PRINTCLIENT repaints the idle surface.
internal static class IdleVideoTests
{
    internal static void AssertBlack(PlayerWindow player)
    {
        const int wmPrintClient = 0x0318, prfClient = 4;
        var hwnd = ((VideoHost)player.Content).Handle;
        var dc = CreateCompatibleDC(0);
        var bitmap = CreateBitmap(2, 2, 1, 32, 0);
        var previous = SelectObject(dc, bitmap);
        try
        {
            if (hwnd == 0 || dc == 0 || bitmap == 0 || previous == 0 ||
                SetPixel(dc, 1, 1, 0xFFFFFF) != 0xFFFFFF)
                throw new InvalidOperationException("Idle surface test could not initialize its memory device context.");
            SendMessageW(hwnd, wmPrintClient, dc, prfClient);
            uint color = GetPixel(dc, 1, 1);
            if (color != 0)
                throw new InvalidOperationException($"The idle video area was not black (COLORREF 0x{color:X8}).");
        }
        finally
        {
            if (previous != 0) SelectObject(dc, previous);
            if (bitmap != 0) DeleteObject(bitmap);
            if (dc != 0) DeleteDC(dc);
        }
    }

    [DllImport("user32.dll")] private static extern nint SendMessageW(nint hwnd, int message, nint wp, nint lp);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateBitmap(int width, int height, uint planes, uint bits, nint data);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] private static extern uint SetPixel(nint dc, int x, int y, uint color);
    [DllImport("gdi32.dll")] private static extern uint GetPixel(nint dc, int x, int y);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
}
