using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Desktop.Services;
using LovisPlayer.Playback;

namespace LovisPlayer.UiTests;

// Real HWNDs, synthetic local video. Leave the desktop, cursor and foreground alone.
internal static class WindowModeTests
{
    private const uint MoveFlags = 0x10 | 4 | 0x20;
    private const int Style = -16, Maximized = 0x01000000;
    private static void Click(Button item) => item.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    public static async Task RunAsync(string? fixtureDirectory = null)
    {
        var root = Directory.CreateTempSubdirectory("LovisPlayer-modes-");
        try
        {
            using var app = new PlayerServices(root.FullName, new HttpClient(new LibraryHandler()));
            app.Settings.Player = new PlaybackOptions { Mute = true, Volume = 0, Resume = false };
            app.Settings.KeepHistory = app.Settings.ReportProgress = app.Settings.Danmaku.Enabled = false;
            if (fixtureDirectory != null)
            {
                await VideoAsync(app, false, PlayerPerformanceTests.EnduranceClip(fixtureDirectory));
                return;
            }
            await VideoAsync(app, false);
            await VideoAsync(app, true);
            var shell = new MainWindow(app)
            {
                ShowActivated = false,
                ShowInTaskbar = false,
                Width = 918,
                Height = 602,
                Left = 0,
                Top = 0,
                WindowStartupLocation = WindowStartupLocation.Manual
            };
            try
            {
                var hwnd = new WindowInteropHelper(shell).EnsureHandle();
                int on = 1;
                if (DwmSetWindowAttribute(hwnd, 13, ref on, 4) != 0) throw new InvalidOperationException("Cloak failed.");
                shell.Show();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                await CheckShortWorkArea(shell);
                await MaxAsync(shell, area =>
                {
                    var dpi = VisualTreeHelper.GetDpi(shell);
                    var root = shell.Shell.RenderSize;
                    if (shell.Shell.Margin != default || Math.Abs(root.Width * dpi.DpiScaleX - area.Work.Width) > 1 ||
                        Math.Abs(root.Height * dpi.DpiScaleY - area.Work.Height) > 1 ||
                        AutomationProperties.GetName(shell.MaximizeButton) != "还原")
                        throw new InvalidOperationException($"Library: {root}, margin {shell.Shell.Margin}, work {area.Work}.");
                    return Task.CompletedTask;
                });
            }
            finally { shell.Close(); }
            Console.WriteLine("PASS  Work area, fullscreen, restore, rapid toggles, launch, video aspect, four corners and HUD alignment.");
        }
        finally { root.Delete(true); }
    }

    private static async Task CheckShortWorkArea(MainWindow shell)
    {
        // Simulate a high DPI work area without modifying the desktop DPI or taskbar.
        var usual = new Size(shell.MinWidth, shell.MinHeight);
        var original = new Size(shell.Width, shell.Height);
        foreach (var area in new[] { new Size(960, 492), new Size(800, 448) })
        {
            WindowBounds.LimitMinimum(shell, usual, area);
            shell.Width = area.Width;
            shell.Height = area.Height;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            foreach (var element in new FrameworkElement[] { shell.Footer, shell.WindowGlass, shell.CollapseSidebar, shell.BrandImage })
            {
                var point = element.TranslatePoint(new Point(element.ActualWidth, element.ActualHeight), shell);
                if (!element.IsVisible || element.ActualHeight < 1 || point.X > area.Width + 1 || point.Y > area.Height + 1)
                    throw new InvalidOperationException($"{element.Name} at {point}, work area {area}.");
            }
        }
        WindowBounds.LimitMinimum(shell, usual, original);
        shell.Width = original.Width;
        shell.Height = original.Height;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (shell.MinHeight != usual.Height || shell.MinWidth != usual.Width)
            throw new InvalidOperationException("Preferred constraints did not return on the larger screen.");
        var disconnected = new PixelRect(3040, 140, 4530, 1300);
        var remaining = new PixelRect(-1920, 48, 0, 1080);
        if (disconnected.CenterIn(remaining) != new PixelRect(-1705, 48, -215, 1080))
            throw new InvalidOperationException("Cannot restore to a smaller display left of the primary.");
        Console.WriteLine("PASS  960 × 492 and 800 × 448 DIP work areas, footer, commands and negative monitor coordinates.");
    }

    private static async Task VideoAsync(PlayerServices app, bool startFull, string? measurementClip = null)
    {
        app.Settings.Player.FullScreen = startFull;
        string sample = measurementClip ?? Path.Combine(AppContext.BaseDirectory, "Assets", "HDR10.mp4");
        var player = new PlayerWindow(app, [new("播放页面", sample) { IsTest = true }], 0)
        {
            Width = 960,
            Height = 720,
            ShowInTaskbar = false,
            ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual
        };
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.Closed += (_, _) => closed.TrySetResult();
        try
        {
            var display = PlayerPerformanceTests.PreparePrimary(player);
            if (measurementClip == null)
            {
                player.Left = 23;
                player.Top = 17;
            }
            player.Show();
            var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
            var owner = new WindowInteropHelper(player).Handle;
            var hud = new WindowInteropHelper(ui).Handle;
            var host = (VideoHost)player.Content;
            var engine = (MpvPlayer)typeof(PlayerWindow).GetProperty("Engine", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(player)!;
            var sw = Stopwatch.StartNew();
            while (player.State.Position < .2 || !ui.Timeline.IsEnabled)
            {
                if (sw.Elapsed.TotalSeconds > 10 || ui.ErrorButtons.IsVisible) throw new TimeoutException("Could not play test clip.");
                await Task.Delay(20);
            }

            var mpv = GetWindow(host.Handle, 5);
            var info = Area(owner);
            var load = player.State.LoadId;
            var sizes = new List<(nint Id, Bounds Area, double Milliseconds)>();
            nint Trace(nint window, int msg, nint wp, nint lp, ref bool handled)
            {
                if (msg == 5) sizes.Add((window, Client(window), sw.Elapsed.TotalMilliseconds));
                return 0;
            }
            HwndSource.FromHwnd(owner)!.AddHook(Trace);
            HwndSource.FromHwnd(hud)!.AddHook(Trace);
            host.MessageHook += Trace;

            void VerifyChange(string stage, Bounds target)
            {
                // A single incorrect WM_SIZE is visible even if the final size looks perfect.
                if (sizes.Any(s => s.Area != target) ||
                    sizes.FindIndex(s => s.Id == host.Handle) > sizes.FindIndex(s => s.Id == hud))
                    throw new InvalidOperationException($"{stage} intermediate geometry: {string.Join(", ", sizes)}. Target {target}.");
                sizes.Clear();
            }

            async Task InspectAsync(string stage, Bounds target, bool full)
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                await CheckVideoAsync(engine, mpv, target);
                PlayerPerformanceTests.CheckPrimary(player, ui, display);
                foreach (var id in new[] { owner, hud, host.Handle, mpv })
                    CheckClient(id, target, id == owner && !full && player.WindowState == WindowState.Normal);
                if (player.State.LoadId != load || !player.State.Loaded ||
                    AutomationProperties.GetName(ui.Full) != (full ? "退出全屏" : "全屏"))
                    throw new InvalidOperationException($"{stage} restarted the media or left the wrong command active.");
                var point = ui.Full.PointToScreen(new Point(ui.Full.ActualWidth, ui.Full.ActualHeight));
                if (point.X > target.Right || point.Y > target.Bottom || point.X <= target.Left || point.Y <= target.Top)
                    throw new InvalidOperationException($"{stage} control at {point} outside {target}.");
                var hostChanges = sizes.Where(s => s.Id == host.Handle).ToArray();
                Console.WriteLine($"  {stage} · {target} · native resizes {hostChanges.Length}.");
                VerifyChange(stage, target);
                sw.Restart();
            }

            if (startFull)
            {
                await InspectAsync("fullscreen on launch", info.Screen, true);
                Click(ui.Maximize);
                var restored = Client(owner);
                var dpi = VisualTreeHelper.GetDpi(player);
                if (Math.Abs(restored.Width - 960 * dpi.DpiScaleX) > 1 || Math.Abs(restored.Height - 720 * dpi.DpiScaleY) > 1 ||
                    Math.Abs(restored.Left - 23 * dpi.DpiScaleX) > 1 || Math.Abs(restored.Top - 17 * dpi.DpiScaleY) > 1)
                    throw new InvalidOperationException($"Wrong bounds after fullscreen startup: {restored}.");
                await InspectAsync("exit via title bar", restored, false);
                return;
            }

            var normal = Client(owner);
            if (measurementClip != null)
            {
                await MeasureTogglesAsync(player, ui, engine, mpv, display, normal, info.Screen);
                return;
            }
            await InspectAsync("normal", normal, false);
            Click(ui.Full);
            await InspectAsync("playing fullscreen", info.Screen, true);
            Click(ui.Full);
            await InspectAsync("playing restored", normal, false);
            Click(ui.Toggle);
            while (!player.State.Paused)
            {
                if (sw.Elapsed.TotalSeconds > 3) throw new TimeoutException("Pause failed.");
                await Task.Delay(20);
            }
            sw.Restart();
            Click(ui.Full);
            await InspectAsync("paused fullscreen", info.Screen, true);
            Click(ui.Full);
            await InspectAsync("paused restored", normal, false);
            for (int i = 0; i < 4; i++)
            {
                Click(ui.Full);
                var target = i % 2 == 0 ? info.Screen : normal;
                CheckClient(owner, target, rounded: i % 2 == 1);
                VerifyChange("rapid toggles", target);
            }
            await InspectAsync("rapid final", normal, false);
            await MaxAsync(player, async area =>
            {
                await InspectAsync("maximized", area.Work, false);
                Click(ui.Full);
                await InspectAsync("max → fullscreen", area.Screen, true);
                // An unchanged client can still have a stale rcWork region after
                // restoring a zoomed fullscreen window or a DWM configuration change.
                var stale = CreateRectRgn(0, 0, area.Screen.Width, area.Screen.Height - 48);
                if (SetWindowRgn(owner, stale, true) == 0)
                {
                    DeleteObject(stale);
                    throw new InvalidOperationException("Could not simulate a clipped fullscreen window.");
                }
                // Windows owns the region from this point on.
                SendMessage(owner, 0x031e, 0, 0);
                await InspectAsync("DWM frame update", area.Screen, true);
                SendMessage(owner, 0x0112, 0xF120, 0);
                await InspectAsync("fullscreen → max", area.Work, false);
                if (player.WindowState != WindowState.Maximized)
                    throw new InvalidOperationException("Fullscreen lost the zoomed state.");
            });
            await InspectAsync("max → normal", normal, false);
            if (!player.State.Paused) throw new InvalidOperationException("Resizing resumed playback.");
        }
        finally
        {
            if (!closed.Task.IsCompleted) player.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(12));
        }
    }

    // Timing is opt-in. Read only mpv's geometry on a worker while the UI thread
    // resizes the layered HUD. These are first observed values, not scan-out times.
    private static async Task MeasureTogglesAsync(PlayerWindow player, PlayerOverlay ui, MpvPlayer engine,
        nint video, DisplayInfo display, Bounds normal, Bounds full)
    {
        Console.WriteLine("  First observed time (ms) · child HWND / mpv geometry / handler returned");
        for (int pair = 0; pair <= 10; pair++)
        {
            if (pair == 6)
            {
                Click(ui.Toggle);
                await Task.Delay(200);
            }
            foreach (var target in new[] { full, normal })
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                await Task.Delay(130);
                PlayerPerformanceTests.CheckPrimary(player, ui, display);
                if (!player.State.Loaded || player.State.Paused != (pair >= 6))
                    throw new InvalidOperationException("Unexpected playback change during measurement.");

                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var timer = new Stopwatch();
                var observer = Task.Run(async () =>
                {
                    await start.Task;
                    double native = 0, osd = 0;
                    while (timer.Elapsed.TotalSeconds < 3)
                    {
                        if (native == 0 && Client(video) == target) native = timer.Elapsed.TotalMilliseconds;
                        if (osd == 0 && await engine.GetAsync("osd-dimensions") is { Length: > 0 } json)
                        {
                            using var data = JsonDocument.Parse(json);
                            var dims = data.RootElement;
                            if (dims.GetProperty("w").GetInt32() == target.Width &&
                                dims.GetProperty("h").GetInt32() == target.Height)
                                osd = timer.Elapsed.TotalMilliseconds;
                        }
                        if (native > 0 && osd > 0) return (native, osd);
                        await Task.Delay(1);
                    }
                    throw new TimeoutException($"Failed to observe the target geometry {target}.");
                });
                timer.Start();
                start.SetResult();
                Click(ui.Full);
                double elapsed = timer.Elapsed.TotalMilliseconds;
                var (nativeAt, osdAt) = await observer;
                CheckClient(video, target);
                string stage = pair == 0 ? "warmup" : pair <= 5 ? "playing" : "paused";
                Console.WriteLine($"  {stage} {pair} {(target == full ? "in" : "out")} · {nativeAt:F1} / {osdAt:F1} / {elapsed:F1}");
            }
        }
        Console.WriteLine("PASS  Fullscreen timings while playing and paused.");
    }

    private static async Task CheckVideoAsync(MpvPlayer engine, nint video, Bounds target)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed.TotalSeconds < 3)
        {
            if (video != 0 && Client(video) == target && await engine.GetAsync("osd-dimensions") is { Length: > 0 } json)
            {
                using var data = JsonDocument.Parse(json);
                int Get(string key) => data.RootElement.GetProperty(key).GetInt32();
                if (Get("w") == target.Width && Get("h") == target.Height)
                {
                    int w = Get("w") - Get("ml") - Get("mr"), h = Get("h") - Get("mt") - Get("mb");
                    if (w <= 0 || h <= 0 || Math.Abs(w - h * (16d / 9)) > 2 ||
                        w < target.Width - 1 && h < target.Height - 1)
                        throw new InvalidOperationException($"Unexpected video aspect: {json}.");
                    return;
                }
            }
            await Task.Delay(15);
        }
        throw new TimeoutException($"Video did not reach {target}.");
    }

    internal static Task ExerciseMaximizedAsync(Window window, Func<Task> check) => MaxAsync(window, _ => check());

    private static async Task MaxAsync(Window window, Func<MonitorInfo, Task> check)
    {
        var id = new WindowInteropHelper(window).Handle;
        var normal = Client(id);
        var style = GetWindowLong(id, Style);
        var area = Area(id);
        var screen = area.Screen;
        try
        {
            // SW_MAXIMIZE activates a window. Drive the same style and geometry messages
            // without activation. Seed values and a proposed rectangle both overshoot.
            var mm = new Sizing { MaxSize = new(screen.Width + 32, screen.Height + 32), MaxPosition = new(-16, -16) };
            SendMessage(id, 0x24, 0, ref mm);
            if (mm.MaxSize.X != area.Work.Width || mm.MaxSize.Y != area.Work.Height ||
                mm.MaxPosition.X != area.Work.Left - screen.Left || mm.MaxPosition.Y != area.Work.Top - screen.Top ||
                mm.MinTrack.X <= 0 || mm.MinTrack.Y <= 0)
                throw new InvalidOperationException($"Wrong maximize limits: {mm.MaxSize}, {mm.MaxPosition}, {mm.MinTrack}.");
            SetWindowLong(id, Style, style | Maximized);
            if (!SetWindowPos(id, 0, screen.Left - 16, screen.Top - 16, screen.Width + 32, screen.Height + 32, MoveFlags))
                throw new InvalidOperationException("Could not simulate maximization.");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (window.WindowState != WindowState.Maximized) throw new InvalidOperationException("Maximize not recognized.");
            CheckClient(id, area.Work);
            Console.WriteLine($"  {window.GetType().Name} · display {screen}, work {area.Work}, min {mm.MinTrack}.");
            await check(area);
        }
        finally
        {
            SetWindowLong(id, Style, style);
            SetWindowPos(id, 0, normal.Left, normal.Top, normal.Width, normal.Height, MoveFlags);
        }
    }

    private static void CheckClient(nint id, Bounds expected, bool rounded = false)
    {
        var b = Client(id);
        if (b != expected) throw new InvalidOperationException($"Expected {expected}, got {b}.");
        nint region = CreateRectRgn(0, 0, 0, 0);
        if (region == 0) throw new InvalidOperationException("Could not allocate a window region.");
        try
        {
            if (GetWindowRgn(id, region) == 0)
            {
                if (rounded) throw new InvalidOperationException("Expected a rounded native client.");
                return;
            }
            foreach (int x in new[] { 0, b.Width - 1 })
                foreach (int y in new[] { 0, b.Height - 1 })
                    if (PtInRegion(region, x, y) == rounded) throw new InvalidOperationException($"Unexpected corner at {x},{y}.");
        }
        finally { DeleteObject(region); }
    }

    private static MonitorInfo Area(nint window)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(window, 2), ref info)) throw new InvalidOperationException("Monitor unavailable.");
        return info;
    }

    private static Bounds Client(nint window)
    {
        System.Drawing.Point origin = new();
        if (!GetClientRect(window, out var client) || !ClientToScreen(window, ref origin))
            throw new InvalidOperationException("Client unavailable.");
        return new(origin.X, origin.Y, origin.X + client.Right, origin.Y + client.Bottom);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Bounds(int Left, int Top, int Right, int Bottom)
    {
        internal int Width => Right - Left;
        internal int Height => Bottom - Top;
        public override string ToString() => $"{Left},{Top} {Width}×{Height}";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Bounds Screen, Work; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Sizing { public System.Drawing.Point Reserved, MaxSize, MaxPosition, MinTrack, MaxTrack; }
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int val, int size);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint cmd);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out Bounds rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref System.Drawing.Point point);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(nint hwnd, int index, int value);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern nint SendMessage(nint hwnd, int msg, nint wp, ref Sizing lp);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern nint SendMessage(nint hwnd, int msg, nint wp, nint lp);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(nint hwnd, nint region, bool redraw);
    [DllImport("user32.dll")] private static extern int GetWindowRgn(nint hwnd, nint region);
    [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int l, int t, int r, int b);
    [DllImport("gdi32.dll")] private static extern bool PtInRegion(nint region, int x, int y);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
}
