using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Services;
using LovisPlayer.Playback;

namespace LovisPlayer.UiTests;

/// <summary>Exercise actual HWND placement and non-client hit testing. All coordinates are
/// local to the test player. No desktop cursor, mouse capture or screen readback.</summary>
internal static class ResizeTests
{
    internal static async Task RunAsync(bool includeDisplayModes = false)
    {
        var root = Directory.CreateTempSubdirectory("LovisPlayer-resize-");
        try
        {
            using var app = new PlayerServices(root.FullName, new HttpClient(new LibraryHandler()));
            app.Settings.Player = new PlaybackOptions { Mute = true, Volume = 0, Resume = false };
            app.Settings.KeepHistory = app.Settings.ReportProgress = app.Settings.Danmaku.Enabled = false;
            string sample = Path.Combine(AppContext.BaseDirectory, "Assets", "HDR10.mp4");
            var player = new PlayerWindow(app, [new("窗口缩放", sample) { IsTest = true }], 0)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Width = 1081,
                Height = 609,
                Left = -6000,
                Top = -6000,
                ShowInTaskbar = false,
                ShowActivated = false
            };
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.Closed += (_, _) => closed.TrySetResult();
            try
            {
                var display = includeDisplayModes ? PlayerPerformanceTests.PreparePrimary(player) : null;
                player.Show();
                var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
                var watch = Stopwatch.StartNew();
                while (player.State.Position < .1 || !ui.Timeline.IsEnabled)
                {
                    if (watch.Elapsed.TotalSeconds > 10 || ui.ErrorButtons.IsVisible)
                        throw new TimeoutException("The resize fixture did not start.");
                    await Task.Delay(20);
                }
                Click(ui.Toggle);
                while (!player.State.Paused)
                {
                    if (watch.Elapsed.TotalSeconds > 12) throw new TimeoutException("The resize fixture did not pause.");
                    await Task.Delay(20);
                }
                var owner = new WindowInteropHelper(player).Handle;
                var hud = new WindowInteropHelper(ui).Handle;
                var video = ((VideoHost)player.Content).Handle;
                await Audit("initial", true);
                await CheckActivationAsync(player, ui, owner, hud);
                var start = Client(owner);
                int rounds = includeDisplayModes ? 64 : 16;
                for (int i = 1; i <= rounds; i++)
                {
                    // Exercise moves, one-pixel changes and sizes not representable in integral DIPs.
                    int change = i % 2 == 0 ? i : -i;
                    int offset = (i + 1) / 2;
                    if (!SetWindowPos(owner, 0, start.X + offset * 2, start.Y + offset, start.Width + change * 3,
                            start.Height + change, NoActivate | NoZOrder))
                        throw new InvalidOperationException("Could not resize the test window.");
                    CheckBounds("native resize", Client(owner), hud);
                    CheckBounds("native resize host", Client(owner), video);
                }
                await Audit($"{rounds} live resizes", true);
                player.Width = 352;
                player.Height = 214;
                await Audit("compact", true);
                if (display != null)
                {
                    player.Width = 980;
                    player.Height = 560;
                    await Audit("restored", true);
                    var middle = new Point(ui.ActualWidth / 2, ui.ActualHeight / 2);
                    player.BeginSurfacePress(middle, 1);
                    player.EndSurfacePress(middle);
                    await Task.Delay((int)Math.Min(320, PlayerWindow.DoubleClickWindow.TotalMilliseconds * .65));
                    if (!player.State.Paused)
                        throw new InvalidOperationException("The first tap fired inside the configured double-click window.");
                    player.BeginSurfacePress(middle, 2);
                    player.EndSurfacePress(middle);
                    await Audit("fullscreen", false);
                    await Task.Delay(PlayerWindow.DoubleClickWindow + TimeSpan.FromMilliseconds(100));
                    if (!player.State.Paused)
                        throw new InvalidOperationException("The fullscreen double-click also toggled playback.");
                    var fullMiddle = new Point(ui.ActualWidth / 2, ui.ActualHeight / 2);
                    player.BeginSurfacePress(fullMiddle, 1);
                    if (player.BeginSurfaceDrag(fullMiddle + new Vector(24, 0)) || player.EndSurfacePress(fullMiddle))
                        throw new InvalidOperationException("A fullscreen drag moved the window or scheduled a click.");
                    Click(ui.Full);
                    await Audit("after fullscreen", true);
                    // SW_MAXIMIZE activates the window. Exercise the same maximized style and
                    // WM_SIZE transition on the cloaked test HWND using SWP_NOACTIVATE.
                    int style = GetWindowLong(owner, Style);
                    try
                    {
                        SetWindowLong(owner, Style, style | Maximized);
                        var area = SystemParameters.WorkArea;
                        var dpi = VisualTreeHelper.GetDpi(player);
                        if (!SetWindowPos(owner, 0, 0, 0, (int)(area.Width * dpi.DpiScaleX),
                                (int)(area.Height * dpi.DpiScaleY), NoActivate | NoZOrder | FrameChanged))
                            throw new InvalidOperationException("Cannot position the maximized test window.");
                        await Audit("maximized", false);
                        if (player.WindowState != WindowState.Maximized)
                            throw new InvalidOperationException("Missing maximized state change.");
                    }
                    finally { SetWindowLong(owner, Style, style); }
                }
                Console.WriteLine("PASS  Edge-to-edge video controls, live resizing, resize handles and button hit tests.");

                async Task Audit(string stage, bool resizable)
                {
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    ui.UpdateLayout();
                    if (display != null) PlayerPerformanceTests.CheckPrimary(player, ui, display);
                    var client = Client(owner);
                    CheckBounds(stage, client, hud);
                    CheckBounds(stage + " video host", client, video);
                    CheckResizeHits(owner, hud, stage, resizable);
                    foreach (Button button in new[] { ui.Exit, ui.Full, ui.GoBack })
                    {
                        var point = new Point(button.ActualWidth / 2, button == ui.Full ? button.ActualHeight - 1 : 1);
                        Point screen = button.PointToScreen(point);
                        if (!button.IsVisible || Hit(hud, (int)screen.X, (int)screen.Y) != 1 ||
                            ui.InputHitTest(button.TranslatePoint(point, ui)) is not DependencyObject target ||
                            (target != button && !button.IsAncestorOf(target)))
                            throw new InvalidOperationException($"{stage}: resize border intercepted {button.Name}.");
                    }
                    CheckShade(ui, client.Width, stage);
                    Console.WriteLine($"  {stage}: owner, controls, host at {client.X},{client.Y}, {client.Width} × {client.Height} px.");
                }
            }
            finally
            {
                if (!closed.Task.IsCompleted) player.Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(12));
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task CheckActivationAsync(PlayerWindow player, PlayerOverlay ui, nint owner, nint hud)
    {
        var center = new Point(ui.ActualWidth / 2, ui.ActualHeight / 2);
        const int mouseActivate = 0x0021, clientDown = (0x0201 << 16) | 1;
        void Tap()
        {
            if (!player.BeginSurfacePress(center, 1) || !player.EndSurfacePress(center))
                throw new InvalidOperationException("The test point did not address the video.");
        }

        // Call only our own window procedures. Neither the cursor nor the desktop
        // foreground changes; WM_MOUSEACTIVATE observes an external window.
        foreach (nint window in new[] { owner, hud })
        {
            SendMessage(window, mouseActivate, window, clientDown);
            Tap();
            await Task.Delay(PlayerWindow.DoubleClickWindow + TimeSpan.FromMilliseconds(100));
            if (!player.State.Paused)
                throw new InvalidOperationException("The first tap after another application had focus toggled playback.");
        }
        player.StartMouseActivation(0, clientDown);
        if (!player.BeginSurfacePress(center, 1) || !player.BeginSurfaceDrag(center + new Vector(20, 0)))
            throw new InvalidOperationException("Restoring focus blocked a drag.");
        // Moving focus between the video owner and the transparent overlay is internal.
        foreach (nint foreground in new[] { owner, hud })
        {
            player.StartMouseActivation(foreground, clientDown);
            Tap();
            var deadline = Stopwatch.StartNew();
            while (player.State.Paused && deadline.Elapsed < PlayerWindow.DoubleClickWindow + TimeSpan.FromSeconds(2)) await Task.Delay(20);
            if (player.State.Paused) throw new InvalidOperationException("A click within the player only changed focus.");
            Click(ui.Toggle);
            while (!player.State.Paused && deadline.Elapsed < PlayerWindow.DoubleClickWindow + TimeSpan.FromSeconds(3)) await Task.Delay(20);
            if (!player.State.Paused) throw new InvalidOperationException("Could not pause after the activation test.");
        }
        Tap();
        SendMessage(hud, 0x001f, 0, 0); // WM_CANCELMODE
        await Task.Delay(PlayerWindow.DoubleClickWindow + TimeSpan.FromMilliseconds(100));
        if (!player.State.Paused) throw new InvalidOperationException("The cancelled click reached the decoder.");
        Console.WriteLine("PASS  Activation-only taps on both HWNDs, immediate drag, internal focus and cancelled clicks.");
    }

    private static void CheckShade(PlayerOverlay ui, int width, string stage)
    {
        // Only render a thin strip of the WPF HUD. Never read the video surface.
        var dpi = VisualTreeHelper.GetDpi(ui);
        int y = (int)Math.Ceiling(3 * dpi.DpiScaleY);
        var strip = new RenderTargetBitmap(width, y + 1, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        strip.Render(ui.TopBar);
        var pixels = new byte[width * 4];
        strip.CopyPixels(new Int32Rect(0, y, width, 1), pixels, pixels.Length, 0);
        int left = pixels[3], right = pixels[^1], reference = pixels[4 * (width / 2) + 3];
        if (left < 128 || Math.Abs(left - reference) > 2 || Math.Abs(right - reference) > 2)
            throw new InvalidOperationException($"{stage}: HUD edge alpha {left}/{reference}/{right}.");
    }

    private static void Click(Button control) => control.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    internal static void CheckPlacement(PlayerWindow player, PlayerOverlay ui, double width, double height)
    {
        var client = Client(new WindowInteropHelper(player).Handle);
        var dpi = VisualTreeHelper.GetDpi(player);
        if (Math.Abs(client.Width - width * dpi.DpiScaleX) > 1 || Math.Abs(client.Height - height * dpi.DpiScaleY) > 1)
            throw new InvalidOperationException($"Requested {width} × {height} DIP, got {client} px.");
        CheckBounds("transport HUD", client, new WindowInteropHelper(ui).Handle);
        CheckBounds("transport video host", client, ((VideoHost)player.Content).Handle);
    }

    private static void CheckBounds(string stage, (int X, int Y, int Width, int Height) expected, nint window)
    {
        var actual = Client(window);
        if (actual != expected)
            throw new InvalidOperationException($"{stage}: expected {expected}, got {actual}.");
    }

    private static (int X, int Y, int Width, int Height) Client(nint window)
    {
        var origin = new System.Drawing.Point();
        if (!GetClientRect(window, out var rect) || !ClientToScreen(window, ref origin))
            throw new InvalidOperationException("Missing client rectangle.");
        return (origin.X, origin.Y, rect.Right, rect.Bottom);
    }

    internal static void CheckResizeHits(nint owner, nint hud, string stage, bool resizable)
    {
        var client = Client(owner);
        int l = client.X + 1, t = client.Y + 1;
        int r = l + client.Width - 3, b = t + client.Height - 3;
        int x = (l + r) / 2, y = (t + b) / 2;
        foreach (var (px, py, side) in new[]
        {
            (l,y,10), (r,y,11), (x,t,12), (l,t,13), (r,t,14), (x,b,15), (l,b,16), (r,b,17)
        })
        {
            int hit = Hit(hud, px, py);
            if (hit != (resizable ? -1 : 1) || (resizable && Hit(owner, px, py) != side))
                throw new InvalidOperationException($"{stage}: hit {hit} at {px},{py}, expected resize side {side}, enabled {resizable}.");
        }
        if (Hit(hud, x, y) != 1)
            throw new InvalidOperationException($"{stage}: the drag and pause area became a resize target.");
    }

    private static int Hit(nint hwnd, int x, int y) =>
        (int)SendMessage(hwnd, 0x0084, 0, (y << 16) | (x & 0xffff));

    private const int Style = -16, Maximized = 0x01000000;
    private const uint NoActivate = 0x0010, NoZOrder = 0x0004, FrameChanged = 0x0020;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref System.Drawing.Point point);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern nint SendMessage(nint hwnd, int msg, nint wParam, nint lParam);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(nint hwnd, int index, int value);
}
