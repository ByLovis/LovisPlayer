using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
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

internal static class PinnedPlayerTests
{
    public static async Task RunAsync()
    {
        CheckResizeGeometry();
        var room = new PixelRect(-960, 60, 0, 780);
        if (room.Fit(16d / 9) != new PixelRect(-960, 150, 0, 690) ||
            room.Fit(9d / 16) != new PixelRect(-683, 60, -278, 780) ||
            room.Fit(0) != room || room.Fit(double.NaN) != room)
            throw new InvalidOperationException("The pinned video must fit inside its original rectangle.");
        var rotated = new PlaybackSnapshot { DecodedAspect = 16d / 9, Rotation = 90 };
        if (Math.Abs(rotated.NativeAspect - 9d / 16) > .001)
            throw new InvalidOperationException("Rotation was ignored.");
        var moved = new PixelRect(-2200, 310, -1240, 850);
        var work = new PixelRect(-2500, 0, -800, 1200);
        var current = moved;
        for (int i = 0; i < 6; i++)
        {
            var portrait = room.FitPinned(rotated.NativeAspect, current, work);
            current = room.FitPinned(16d / 9, portrait, work);
            if (portrait != new PixelRect(-1923, 220, -1518, 940) || current != moved)
                throw new InvalidOperationException("Changing aspect lost the dragged centre or shrank the pin repeatedly.");
        }
        var smallWork = new PixelRect(-1920, 0, -1280, 480);
        if (room.Around(moved, work) != new PixelRect(-2200, 220, -1240, 940) ||
            room.Around(moved, smallWork) != smallWork ||
            room.Around(new(-910, 990, -810, 1070), work) != new PixelRect(-1760, 480, -800, 1200))
            throw new InvalidOperationException("Restoring a pin missed its centre or crossed the destination work area.");
        if (room.FitPinned(16d / 9, new(-1350, 368, -1240, 468), smallWork) != new PixelRect(-1920, 120, -1280, 480) ||
            room.FitPinned(16d / 9, new(-26000, -23000, -25040, -22460), null).Left != -26000)
            throw new InvalidOperationException("Pinning moved a window beyond its monitor or exposed a hidden window.");

        var root = Directory.CreateTempSubdirectory("LovisPlayer-pin-");
        try
        {
            using var app = new PlayerServices(root.FullName, new HttpClient(new LibraryHandler()));
            app.Settings.KeepHistory = app.Settings.ReportProgress = false;
            foreach (bool startup in new[] { false, true })
                await VerifyAsync(app, startup, root.FullName);
        }
        finally { root.Delete(true); }
        Console.WriteLine("PASS  Eight pinned resize grips, aspect changes, hidden overlays, drag and taps, maximize guard, retry and restoration.");
    }

    private static void CheckResizeGeometry()
    {
        // Negative monitor origin, 150% DPI. All coordinates are physical pixels.
        var work = new PixelRect(-1920, 40, 0, 1080);
        const int minimum = 144;
        var wide = new PixelRect(-1260, 300, -620, 660);
        foreach (var start in new[] { wide, new PixelRect(-1120, 160, -760, 800) })
        {
            double aspect = (double)start.Width / start.Height;
            for (int edge = 1; edge <= 8; edge++)
            {
                // WMSZ_LEFT through WMSZ_BOTTOMRIGHT. Move a corner on just
                // one axis to catch a lagging or unresponsive diagonal grip.
                int x = edge is 1 or 4 or 7 ? -1 : edge is 2 or 5 or 8 ? 1 : 0;
                int y = edge is 3 or 4 or 5 ? -1 : edge is 6 or 7 or 8 ? 1 : 0;
                foreach (int sign in new[] { -1, 1 })
                {
                    int dx = sign * start.Width / 10, dy = sign * start.Height / 10;
                    var expected = new PixelRect(start.Left + (x - 1) * dx / 2, start.Top + (y - 1) * dy / 2,
                        start.Right + (x + 1) * dx / 2, start.Bottom + (y + 1) * dy / 2);
                    var proposed = x == 0 || y != 0 && sign < 0
                        ? start with { Top = expected.Top, Bottom = expected.Bottom }
                        : start with { Left = expected.Left, Right = expected.Right };
                    var actual = start.ResizePinned(proposed, edge, aspect, minimum, work);
                    if (actual != expected)
                        throw new InvalidOperationException($"Pinned edge {edge} expected {expected}, got {actual}.");
                }
            }

            var tiny = start.ResizePinned(start with { Right = start.Left + 1, Bottom = start.Top + 1 },
                8, aspect, minimum, work);
            var large = start.ResizePinned(start with { Bottom = work.Bottom + 500 }, 6, aspect, minimum, work);
            if (Math.Min(tiny.Width, tiny.Height) != minimum || tiny.Left != start.Left || tiny.Top != start.Top ||
                Math.Abs(tiny.Width - tiny.Height * aspect) > 1 || large.Top != start.Top || large.Height <= start.Height ||
                large.Bottom > work.Bottom || large.Left < work.Left || large.Right > work.Right ||
                Math.Abs(large.Width - large.Height * aspect) > 1)
                throw new InvalidOperationException($"Invalid pinned size limits: {tiny}, {large}.");
        }

        // After a portrait clip fits inside a manually shrunk landscape window,
        // the next one-pixel drag must start at the displayed size.
        var narrow = new PixelRect(-1050, 140, -996, 236);
        var grown = narrow.ResizePinned(narrow with { Right = narrow.Right + 1 }, 2, 9d / 16, 96, work);
        if (grown != new PixelRect(-1050, 139, -995, 237) || grown.Fit(9d / 16) != grown)
            throw new InvalidOperationException($"Portrait resize jumped at the minimum: {narrow} → {grown}.");
        var film = grown.FitPinned(2.4, grown, work, minimum: 48);
        var tall = film.FitPinned(9d / 21, film, work, minimum: 48);
        if (film.Width != 115 || film.Height != 48 || tall.Width != 48 || tall.Height != 112)
            throw new InvalidOperationException($"Minimum pinned dimensions broke the aspect: {film} → {tall}.");
        var rounded = new PixelRect(0, 0, 1734, 975);
        if (rounded.Fit(16d / 9) != rounded)
            throw new InvalidOperationException("Re-fitting the rounded size lost a pixel.");

        // Opposing corner motion must cross the diagonal continuously, even
        // when the larger relative delta switches axes in a single pixel.
        for (int delta = -1; delta <= 1; delta++)
        {
            var proposal = wide with { Right = wide.Right + 64, Bottom = wide.Bottom - 36 + delta };
            var actual = wide.ResizePinned(proposal, 8, 16d / 9, minimum, work);
            if (actual.Left != wide.Left || actual.Top != wide.Top || actual.Height != wide.Height + delta ||
                Math.Abs(actual.Width - actual.Height * 16d / 9) > 1)
                throw new InvalidOperationException($"Opposing grip motion jumped: {proposal} → {actual}.");
        }
    }

    private static string PortraitClip(string folder)
    {
        // A tiny silent vertical source, decoded by the actual player without ffmpeg.exe.
        string path = Path.Combine(folder, "portrait.y4m");
        using var stream = File.Create(path);
        stream.Write("YUV4MPEG2 W36 H64 F24:1 Ip A1:1 C420jpeg\n"u8);
        byte[] frame = new byte[36 * 64 * 3 / 2];
        Array.Fill(frame, (byte)128);
        for (int i = 0; i < 24 * 8; i++)
        {
            stream.Write("FRAME\n"u8);
            stream.Write(frame);
        }
        return path;
    }

    // Only contact our cloaked HWND. Never enter a real OS mouse loop.
    private const int EnterSizeMove = 0x0231, Sizing = 0x0214, ExitSizeMove = 0x0232;

    private static PixelRect Drag(nint owner, int edge, PixelRect proposed)
    {
        if (SendMessage(owner, Sizing, edge, ref proposed) != 1 || !proposed.Apply(owner))
            throw new InvalidOperationException($"Pinned WM_SIZING failed for edge {edge}.");
        return proposed;
    }

    private static PixelRect ResizeOnce(nint owner, PixelRect current, int right)
    {
        SendMessage(owner, EnterSizeMove, 0, 0);
        try { return Drag(owner, 2, current with { Right = right }); }
        finally { SendMessage(owner, ExitSizeMove, 0, 0); }
    }

    private static async Task<PixelRect> ResizeAsync(nint owner, PixelRect start, int width)
    {

        var actual = start;
        SendMessage(owner, EnterSizeMove, 0, 0);
        try
        {
            foreach (int step in new[] { (start.Width + width) / 2, width })
            {
                actual = Drag(owner, 2, start with { Right = start.Left + step });
                // Cross at least one ordinary player tick inside the same native drag.
                await Task.Delay(200);
                if (!PixelRect.GetWindowRect(owner, out var current) || current != actual ||
                    actual.Width != step || actual.Height != Math.Round(step * 9d / 16) ||
                    actual.Left != start.Left || Math.Abs((actual.Top + actual.Bottom) - (start.Top + start.Bottom)) > 1)
                    throw new InvalidOperationException($"Right edge drifted during resize: {start} → {actual} → {current}.");
            }
        }
        finally { SendMessage(owner, ExitSizeMove, 0, 0); }

        // Simulate Esc during a corner drag. The last proposal must not replace
        // the restored size when the next video loads.
        SendMessage(owner, EnterSizeMove, 0, 0);
        try
        {
            var tentative = Drag(owner, 4, actual with { Left = actual.Left + 47, Top = actual.Top + 47 });
            if (tentative.Width >= actual.Width || tentative.Right != actual.Right ||
                tentative.Bottom != actual.Bottom || !actual.Apply(owner))
                throw new InvalidOperationException($"Top-left resize or cancellation failed: {actual} → {tentative}.");
        }
        finally { SendMessage(owner, ExitSizeMove, 0, 0); }
        return actual;
    }

    private static async Task VerifyAsync(PlayerServices app, bool startup, string folder)
    {
        app.Settings.Player = new PlaybackOptions { AlwaysOnTop = startup, Mute = true, Volume = 0, Resume = false };
        string sample = Path.Combine(AppContext.BaseDirectory, "Assets", "HDR10.mp4");
        var test = new PlayItem("置顶测试", sample) { IsTest = true };
        var vertical = new PlayItem("竖屏测试", PortraitClip(folder)) { IsTest = true };
        IReadOnlyList<PlayItem> queue = startup ? [test] : [test, test, vertical, test, vertical, test, vertical, test];
        var player = new PlayerWindow(app, queue, 0)
        {
            Width = Math.Min(startup ? 390 : 960, SystemParameters.WorkArea.Width - 80),
            Height = Math.Min(startup ? 440 : 720, SystemParameters.WorkArea.Height - 80),
            ShowInTaskbar = false,
            ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual
        };
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.Closed += (_, _) => closed.TrySetResult();
        try
        {
            var display = PlayerPerformanceTests.PreparePrimary(player);
            player.Left = SystemParameters.WorkArea.Left + 29;
            player.Top = SystemParameters.WorkArea.Top + 31;
            var id = new WindowInteropHelper(player).Handle;
            PixelRect Bounds() => PixelRect.GetWindowRect(id, out var rect) ? rect :
                throw new InvalidOperationException("Missing player bounds.");
            var original = Bounds();
            var target = original.Fit(16d / 9);
            var resizeMode = player.ResizeMode;
            player.Show();
            var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
            static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            async Task Wait(Func<bool> done, bool expectError = false)
            {
                var sw = Stopwatch.StartNew();
                while (!done())
                {
                    if (sw.Elapsed.TotalSeconds > 6 || !expectError && ui.ErrorButtons.IsVisible)
                    {
                        var video = ((VideoHost)player.Content).Handle;
                        PixelRect.GetWindowRect(video, out var host);
                        PixelRect.GetWindowRect(GetWindow(video, 5), out var child);
                        var engine = (MpvPlayer)typeof(PlayerWindow).GetProperty("Engine", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(player)!;
                        var width = await engine.GetAsync("osd-dimensions/w").WaitAsync(TimeSpan.FromSeconds(2));
                        throw new TimeoutException($"Pinned video: actual {Bounds()}, wanted {target}, original {original}, " +
                            $"host {host}, renderer {child}, osd-width {width}, source {player.State.NativeAspect}, " +
                            $"viewport {player.State.Viewport}, pause {player.State.Paused}.");
                    }
                    await Task.Delay(20);
                }
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            }

            await Wait(() => player.State.Started && player.State.Position > .2 &&
                Math.Abs(player.State.NativeAspect - 16d / 9) < .001 && player.State.Viewport.PictureWidth > 0);
            if (!startup)
            {
                Click(ui.Stats);
                await Wait(() => ui.Drawer.IsVisible);
                Click(ui.Pin);
            }
            await Wait(() => Bounds() == target && player.State.Viewport.Height == target.Height);
            PlayerPerformanceTests.CheckPrimary(player, ui, display);
            if (ui.Unpin.Foreground != Ui.ColorOf("BrandAccent") || ui.Unpin.Background is not SolidColorBrush { Color.A: 0 } ||
                ui.Pin.Foreground == ui.Unpin.Foreground || ui.Pin.Background is not SolidColorBrush { Color.A: 0 })
                throw new InvalidOperationException("Only the active pin glyph should use the ticket color.");
            if (!player.Topmost || !app.Settings.Player.AlwaysOnTop || ui.PinnedAction.IsVisible ||
                ui.TopBar.IsVisible || ui.Danmaku.IsVisible || ui.HudChrome.IsVisible || ui.Bottom.IsVisible ||
                ui.NetworkBadge.IsVisible || ui.Drawer.IsVisible || ui.TransportLayer.IsVisible)
                throw new InvalidOperationException("Unfocused pinned player did not leave a clean picture.");
            const int wmSysCommand = 0x0112, scMaximize = 0xF030;
            SendMessage(id, wmSysCommand, scMaximize, 0);
            if (player.ResizeMode != resizeMode || player.WindowState != WindowState.Normal || Bounds() != target)
                throw new InvalidOperationException("Windows could maximize a pinned player.");
            var viewport = player.State.Viewport;
            if (Math.Abs(viewport.PictureWidth - target.Width) > 1 || Math.Abs(viewport.PictureHeight - target.Height) > 1)
                throw new InvalidOperationException("Pinned video has unexpected letterboxing.");
            ResizeTests.CheckResizeHits(id, new WindowInteropHelper(ui).Handle, "pinned", true);
            var top = new Point(12, 12);
            var bottom = new Point(ui.ActualWidth - 12, ui.ActualHeight - 12);
            if (!player.BeginSurfacePress(top, 1) || !player.EndSurfacePress(top))
                throw new InvalidOperationException("Top-edge pause missed.");
            await Wait(() => player.State.Paused);
            player.Reveal();
            if (ui.TopBar.IsVisible || ui.Bottom.IsVisible || ui.Message.IsVisible)
                throw new InvalidOperationException("Pointer reveal brought the HUD back.");
            if (!player.BeginSurfacePress(bottom, 1) || !player.BeginSurfaceDrag(bottom - new Vector(16, 18)) ||
                player.EndSurfacePress(bottom))
                throw new InvalidOperationException("Bottom drag also completed a click.");
            if (!player.State.Paused || !player.BeginSurfacePress(bottom, 2) || !player.EndSurfacePress(bottom))
                throw new InvalidOperationException("A pinned tap was mistaken for a fullscreen action.");
            await Wait(() => !player.State.Paused);
            if (Bounds() != target) throw new InvalidOperationException("A pinned tap resized the window.");
            if (startup)
            {
                string missing = Path.Combine(folder, "retry.mp4");
                player.OpenAdditional([missing]);
                await Wait(() => ui.ErrorButtons.IsVisible, expectError: true);
                if (player.Topmost || player.ResizeMode != resizeMode || !app.Settings.Player.AlwaysOnTop ||
                    !ui.Retry.IsVisible || !ui.CancelPlayback.IsVisible)
                    throw new InvalidOperationException("The error screen hid retry or discarded the pin preference.");
                File.Copy(sample, missing);
                Click(ui.Retry);
                await Wait(() => player.State.Started && player.State.Position > .1 && player.Topmost &&
                    Bounds() == target && !ui.HudChrome.IsVisible);
            }
            else
            {
                // Simulate an external placement with a new centre and a changed aspect.
                var resized = new PixelRect(target.Left + 24, target.Top + 8, target.Right, target.Bottom);
                if (!resized.Apply(id)) throw new InvalidOperationException("Could not simulate a new window placement.");
                var moved = original.FitPinned(16d / 9, resized, null);
                await Wait(() => Bounds() == moved);

                // Resize while paused and give the ordinary 120 ms update loop
                // time to catch the old regression that forced the original size.
                Click(ui.Toggle);
                await Wait(() => player.State.Paused);
                // Rounding the height back to a width would cost one pixel here.
                int width = (int)Math.Round(moved.Width * .9 / 16) * 16 + 6;
                var chosen = await ResizeAsync(id, moved, width);
                await Wait(() => player.State.Viewport.Width == chosen.Width && player.State.Viewport.Height == chosen.Height);
                await Task.Delay(300);
                if (Bounds() != chosen || !player.State.Paused)
                    throw new InvalidOperationException($"Pinned resize changed playback or snapped back: {chosen} → {Bounds()}.");
                Click(ui.Toggle);
                await Wait(() => !player.State.Paused);

                foreach (double aspect in new[] { 16d / 9, 9d / 16, 16d / 9 })
                {
                    long load = player.State.LoadId;
                    Click(ui.Next);
                    await Wait(() => player.State.LoadId != load && player.State.Started && player.State.Position > .15 &&
                        Math.Abs(player.State.NativeAspect - aspect) < .001 &&
                        Math.Abs(Bounds().Width - Bounds().Height * aspect) <= 1 &&
                        player.State.Viewport.Width == Bounds().Width && player.State.Viewport.Height == Bounds().Height);
                    var actual = Bounds();
                    var video = player.State.Viewport;
                    if (!player.Topmost || ui.HudChrome.IsVisible || ui.PinnedAction.IsVisible ||
                        Math.Abs(video.PictureWidth - actual.Width) > 1 || Math.Abs(video.PictureHeight - actual.Height) > 1 ||
                        aspect > 1 && (actual.Width != chosen.Width || actual.Height != chosen.Height ||
                        Math.Abs(actual.Left - chosen.Left) > 1 || Math.Abs(actual.Top - chosen.Top) > 1))
                        throw new InvalidOperationException($"Pinned queue lost the chosen size: {chosen} → {actual}, {video}.");
                    ResizeTests.CheckResizeHits(id, new WindowInteropHelper(ui).Handle, "pinned queue", true);
                    var dpi = VisualTreeHelper.GetDpi(player);
                    ResizeTests.CheckPlacement(player, ui, actual.Width / dpi.DpiScaleX, actual.Height / dpi.DpiScaleY);
                }
                Console.WriteLine($"  Pinned resize {moved.Width}×{moved.Height} → {chosen.Width}×{chosen.Height}, same aspect, portrait and back.");

                // A small portrait selection may not contain the next landscape
                // clip at WPF's minimum height. Keep both dimensions proportional
                // without overwriting the user's preferred portrait size.
                async Task<PixelRect> NextSize(double aspect)
                {
                    long load = player.State.LoadId;
                    Click(ui.Next);
                    await Wait(() => player.State.LoadId != load && player.State.Started && player.State.Position > .2 &&
                        Math.Abs(player.State.NativeAspect - aspect) < .001 &&
                        player.State.Viewport.Width == Bounds().Width && player.State.Viewport.Height == Bounds().Height);
                    return Bounds();
                }
                ResizeOnce(id, chosen, chosen.Left + 1);
                var small = await NextSize(9d / 16);
                var adjusted = ResizeOnce(id, small, small.Right + 1);
                var horizontal = await NextSize(16d / 9);
                int minimum = (int)Math.Ceiling(player.MinHeight * VisualTreeHelper.GetDpi(player).DpiScaleY);
                if (adjusted.Width != small.Width + 1 || horizontal.Height != minimum ||
                    Math.Abs(horizontal.Width - horizontal.Height * 16d / 9) > 1)
                    throw new InvalidOperationException($"Small pin lost its ratio: {small} → {adjusted} → {horizontal}, minimum {minimum}.");
                var returned = await NextSize(9d / 16);
                if (returned.Width != adjusted.Width || returned.Height != adjusted.Height)
                    throw new InvalidOperationException($"Lost small portrait choice: {adjusted} → {returned}.");
                var last = await NextSize(16d / 9);
                Console.WriteLine($"  Small pin {adjusted.Width}×{adjusted.Height} → {horizontal.Width}×{horizontal.Height} → {returned.Width}×{returned.Height}.");

                // Move the small pin once more. Unpinning must use its committed
                // centre, even though WPF is about to raise the minimum size.
                int left = original.Left + 19, topY = original.Top + 13;
                int x = left + (original.Width - last.Width) / 2;
                int y = topY + (original.Height - last.Height) / 2;
                var relocated = new PixelRect(x, y, x + last.Width, y + last.Height);
                if (!relocated.Apply(id, redraw: true) || Bounds() != relocated)
                    throw new InvalidOperationException("Could not move the small pin.");
                original = new(left, topY, left + original.Width, topY + original.Height);
                target = original.Fit(16d / 9);
            }
            Click(ui.Unpin);
            await Wait(() => !player.Topmost && Bounds() == original && ui.Bottom.IsVisible);
            PlayerPerformanceTests.CheckPrimary(player, ui, display);
            if (!ui.Pin.IsVisible || app.Settings.Player.AlwaysOnTop || !ui.TopBar.IsVisible || !ui.Danmaku.IsVisible ||
                player.ResizeMode != resizeMode)
                throw new InvalidOperationException("Pin state remained active after restore.");
            if (!startup)
            {
                Click(ui.Full);
                await Wait(() => Bounds() != original);
                var full = Bounds();
                Click(ui.Pin);
                await Wait(() => player.Topmost && Bounds() == target);
                Click(ui.Unpin);
                await Wait(() => !player.Topmost && Bounds() == full);
                Click(ui.Full);
                await Wait(() => Bounds() == original);
                PlayerPerformanceTests.CheckPrimary(player, ui, display);
            }
            Console.WriteLine($"  Pinned {original.Width}×{original.Height} → {target.Width}×{target.Height} → restored.");
        }
        finally
        {
            if (!closed.Task.IsCompleted) player.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(12));
        }
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint hwnd, int message, nint wParam, ref PixelRect lParam);
    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint hwnd, int command);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint hwnd, int message, nint wParam, nint lParam);
}
