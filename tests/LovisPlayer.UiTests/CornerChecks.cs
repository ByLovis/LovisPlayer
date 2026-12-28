using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Desktop.Services;
using LovisPlayer.Playback;

namespace LovisPlayer.UiTests;

internal static partial class Program
{
    // Opt-in HWND checks. All windows, including the transparent HUD, are
    // cloaked before Show. No mouse, keyboard, foreground or display changes.
    private static async Task CornerChecksAsync(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new TestFailure("A remote HTTPS video is required for corner checks.");
        var root = Directory.CreateTempSubdirectory("LovisPlayer-corners-");
        try
        {
            DanmakuBadgeTests.Check();
            using var app = new PlayerServices(root.FullName);
            app.Settings.KeepHistory = app.Settings.ReportProgress = app.Settings.Danmaku.Enabled = false;
            app.Settings.Player = new() { Mute = true, Volume = 0, Subtitles = false, Resume = false, AutoNext = false, BufferMb = 32 };
            var shell = new MainWindow(app) { Width = 938, Height = 612 };
            try
            {
                CornerProbe.ShowCloaked(shell);
                await Idle(shell);
                if (shell.NavigationGlass.Radius != Corners.Panel || shell.NavPill.Radius != Corners.Control ||
                    shell.SearchBorder.Radius != Corners.Control || shell.WindowGlass.Radius != shell.HistoryGlass.Radius)
                    throw new TestFailure("Library glass does not use the shared corner sizes.");
                await CornerProbe.ResizeAsync(shell);
                var sheet = new Sheet(shell, "设置");
                try
                {
                    sheet.Hint("语音识别");
                    CornerProbe.ShowCloaked(sheet);
                    await CornerProbe.InspectAsync(sheet, true);
                }
                finally { sheet.Close(); }
                await WindowModeTests.ExerciseMaximizedAsync(shell, () => CornerProbe.InspectAsync(shell, false));
                await CornerProbe.InspectAsync(shell, true);
            }
            finally { shell.Close(); }

            var player = new PlayerWindow(app, [new PlayItem("Remote video", url) { IsTest = true }], 0)
            {
                Width = 916,
                Height = 594,
                ShowActivated = false,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual
            };
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.Closed += (_, _) => closed.TrySetResult();
            try
            {
                var display = PlayerPerformanceTests.PreparePrimary(player);
                player.Show();
                var hud = player.OwnedWindows.OfType<PlayerOverlay>().Single();
                await Until(() => player.State.Started || hud.ErrorButtons.IsVisible || closed.Task.IsCompleted,
                    () => "Remote video startup timed out.");
                if (!player.State.Started || hud.ErrorButtons.IsVisible || closed.Task.IsCompleted)
                    throw new TestFailure("Remote playback did not start.");
                long load = player.State.LoadId;
                if (hud.PlaybackGroup.Radius != Corners.Panel || hud.Drawer.Radius != Corners.Panel ||
                    hud.BackGlass.Radius != Corners.Control || hud.NetworkBadge.CornerRadius != Corners.SmallRadius)
                    throw new TestFailure("Player glass does not use the shared corner sizes.");
                await CornerProbe.ResizeAsync(player, hud);
                player.Reveal();
                Fire(hud.Subtitle);
                var engine = (MpvPlayer)typeof(PlayerWindow).GetProperty("Engine",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(player)!;
                await CheckDrawerGlassAsync(player, hud, engine);
                if (LiquidGlass.CanIlluminate(hud) && !player.VideoGlassCooling &&
                    engine.Snapshot.Diagnostics.Renderer.StartsWith("gpu-next", StringComparison.Ordinal))
                {
                    await engine.CaptureWindowAsync().WaitAsync(Timeout);
                    if ((await engine.GetAsync("vo-passes"))?.Contains("LovisPlayer video glass") != true)
                        throw new TestFailure("The video renderer did not execute the glass shader.");
                    Console.WriteLine("  GPU glass pass confirmed on a rendered frame.");
                }
                Fire(hud.Subtitle);
                Fire(hud.Pin);
                await CornerProbe.InspectAsync(player, true, hud);
                if (!player.Topmost) throw new TestFailure("Failed to enter pinned mode.");
                Fire(hud.Unpin);
                await CornerProbe.InspectAsync(player, true, hud);
                if (player.Topmost) throw new TestFailure("Failed to exit pinned mode.");
                await WindowModeTests.ExerciseMaximizedAsync(player, async () =>
                {
                    await CornerProbe.InspectAsync(player, false, hud);
                    Fire(hud.Full);
                    await CornerProbe.InspectAsync(player, false, hud);
                    Fire(hud.Full);
                    await CornerProbe.InspectAsync(player, false, hud);
                    if (player.WindowState != WindowState.Maximized)
                        throw new TestFailure("Fullscreen lost the maximized state.");
                });
                await CornerProbe.InspectAsync(player, true, hud);
                Fire(hud.Full);
                await CornerProbe.InspectAsync(player, false, hud);
                if (AutomationProperties.GetName(hud.Full) != "退出全屏")
                    throw new TestFailure("Player did not enter fullscreen.");
                Fire(hud.Full);
                await CornerProbe.InspectAsync(player, true, hud);
                for (int i = 0; i < 4; i++) Fire(hud.Full);
                await CornerProbe.InspectAsync(player, true, hud);
                PlayerPerformanceTests.CheckPrimary(player, hud, display);
                if (player.State.LoadId != load || !player.State.Loaded || AutomationProperties.GetName(hud.Full) != "全屏")
                    throw new TestFailure("Playback or window state changed after fullscreen.");
            }
            finally
            {
                if (!closed.Task.IsCompleted) player.Close();
                await closed.Task.WaitAsync(Timeout);
            }
            Console.WriteLine("PASS  Library, dialog, video and HUD corners during resize, pin, maximize, rapid fullscreen and restore.");
        }
        finally { root.Delete(recursive: true); }
    }

    private static class CornerProbe
    {
        public static void ShowCloaked(Window window)
        {
            window.ShowActivated = window.ShowInTaskbar = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = window.Top = 0;
            nint hwnd = new WindowInteropHelper(window).EnsureHandle();
            int on = 1;
            if (DwmSetWindowAttribute(hwnd, 13, ref on, sizeof(int)) != 0 || !Cloaked(hwnd))
                throw new TestFailure("Could not cloak the corner probe.");
            window.Show();
        }

        private static bool Cloaked(nint hwnd) => DwmGetWindowAttribute(hwnd, 14, out int value, sizeof(int)) == 0 && value != 0;

        public static async Task ResizeAsync(Window owner, PlayerOverlay? hud = null)
        {
            await InspectAsync(owner, true, hud);
            nint hwnd = new WindowInteropHelper(owner).Handle;
            if (!PixelRect.GetWindowRect(hwnd, out var original)) throw new TestFailure("Missing original bounds.");
            // Resize by odd physical pixels so a stale clip or DIP rounding error is detectable.
            foreach (int delta in new[] { 23, 47, 0 })
            {
                var rect = original with { Right = original.Right + delta, Bottom = original.Bottom + 2 * delta };
                if (!rect.Apply(hwnd, redraw: true)) throw new TestFailure("Resize rejected.");
                await InspectAsync(owner, true, hud);
                if (!PixelRect.GetWindowRect(hwnd, out var actual) || actual != rect)
                    throw new TestFailure($"Expected {rect} after resize, got {actual}.");
            }
        }

        public static async Task InspectAsync(Window owner, bool rounded, PlayerOverlay? hud = null)
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var hwnd = new WindowInteropHelper(owner).Handle;
            if (!Cloaked(hwnd) || owner.IsActive || !PixelRect.GetWindowRect(hwnd, out var rect))
                throw new TestFailure("Corner probe is not cloaked or lacks window bounds.");
            if (hud != null)
            {
                var layer = hud.LayerRoot;
                if (rounded ? layer.Clip is not RectangleGeometry clip || clip.RadiusX != Corners.Window ||
                    clip.RadiusY != Corners.Window || clip.Rect != new Rect(layer.RenderSize) : layer.Clip != null)
                    throw new TestFailure($"HUD clip inconsistent with {layer.RenderSize}, rounded={rounded}.");
            }
            var region = CreateRectRgn(0, 0, 0, 0);
            if (region == 0) throw new TestFailure("Failed to allocate the region probe.");
            try
            {
                // No custom region is a valid square window. Rounded windows
                // must have a region with all four corners excluded.
                if (GetWindowRgn(hwnd, region) == 0)
                {
                    if (rounded) throw new TestFailure($"{owner.GetType().Name} lacks a rounded region.");
                    return;
                }
                int right = rect.Width - 1, bottom = rect.Height - 1;
                if (rounded)
                {
                    double radius = Corners.Window * VisualTreeHelper.GetDpi(owner).DpiScaleX;
                    int diagonal = 0;
                    while (diagonal <= radius && !PtInRegion(region, diagonal, diagonal)) diagonal++;
                    if (Math.Abs(diagonal - radius * (1 - Math.Sqrt(.5))) > 1.5)
                        throw new TestFailure($"{owner.GetType().Name} diagonal inset {diagonal}px for radius {radius}px.");
                }
                foreach (int x in new[] { 0, right })
                    foreach (int y in new[] { 0, bottom })
                        if (PtInRegion(region, x, y) == rounded)
                            throw new TestFailure($"{owner.GetType().Name} corner {x},{y}, rounded={rounded}.");
                if (!PtInRegion(region, right / 2, 0) || !PtInRegion(region, right / 2, bottom) ||
                    !PtInRegion(region, 0, bottom / 2) || !PtInRegion(region, right, bottom / 2))
                    throw new TestFailure($"{owner.GetType().Name} region clips a straight edge.");
            }
            finally { DeleteObject(region); }
        }

        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, int key, ref int value, int size);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int key, out int value, int size);
        [DllImport("user32.dll")] private static extern int GetWindowRgn(nint hwnd, nint region);
        [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
        [DllImport("gdi32.dll")] private static extern bool PtInRegion(nint region, int x, int y);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    }
}
