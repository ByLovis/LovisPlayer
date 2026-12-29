using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Desktop.Services;
using LovisPlayer.Playback;

namespace LovisPlayer.UiTests;

/// <summary>Only the packaged test clip is read back, directly from mpv. No desktop capture.</summary>
internal static class VideoGlassTests
{
    internal static async Task RunAsync(string? captures)
    {
        CheckBudget();
        var root = Directory.CreateTempSubdirectory("LovisPlayer-VideoGlass-");
        try
        {
            using var app = new PlayerServices(root.FullName, new HttpClient(new LibraryHandler()));
            app.Settings.Player = new PlaybackOptions { Mute = true, Volume = 0, Resume = false };
            app.Settings.KeepHistory = app.Settings.ReportProgress = app.Settings.Danmaku.Enabled = false;
            string clip = Path.Combine(AppContext.BaseDirectory, "Assets", "HDR10.mp4");
            await CheckAsync(app, clip, root.FullName, captures);
            if (captures != null)
            {
                string movie = await PreviewMovieAsync(root.FullName);
                await CheckAsync(app, movie, root.FullName, captures, artwork: true);
            }
        }
        finally { root.Delete(true); }
    }

    internal static async Task<string> PreviewMovieAsync(string folder, string crop = "crop=1800:736:334:0")
    {
        string panorama = Path.Combine(folder, "Horizon.png");
        using (var source = Application.GetResourceStream(new Uri("pack://application:,,,/LovisPlayer;component/Assets/Horizon.png")).Stream)
        using (var image = File.Create(panorama)) source.CopyTo(image);
        // --capture alone needs ffmpeg. Give the artwork a real seekable
        // timeline, so the preview also exercises duration and the rail.
        string movie = Path.Combine(folder, "Horizon.mp4");
        using var encoder = Process.Start(new ProcessStartInfo("ffmpeg.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "-nostdin", "-loglevel", "error", "-n", "-loop", "1", "-framerate", "24",
                "-i", panorama, "-vf", crop, "-an", "-t", "8", "-c:v", "libx264",
                "-preset", "veryfast", "-crf", "14", "-pix_fmt", "yuv420p", movie }
        }) ?? throw new InvalidOperationException("Cannot start ffmpeg to make a silent preview.");
        await encoder.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        if (encoder.ExitCode != 0) throw new InvalidOperationException("Cannot encode the test panorama.");
        return movie;
    }

    private static void CheckBudget()
    {
        var budget = new VideoGlassBudget();
        void Test(long ms, long count, bool expected, bool attached = true, bool paused = false, long load = 1, long restart = 1)
        {
            var state = new PlaybackSnapshot
            {
                Started = true,
                Loaded = true,
                Paused = paused,
                LoadId = load,
                RestartCount = restart,
                Diagnostics = new PlaybackDiagnostics { DroppedFrames = count }
            };
            if (budget.Allow(state, ms, attached) != expected || budget.Cooling == expected)
                throw new InvalidOperationException($"Wrong video glass budget at {ms} ms.");
        }
        Test(0, 0, true);
        Test(200, 12, true); // A single startup spike is insufficient.
        Test(1500, 15, true);
        Test(1700, 16, false);
        Test(6000, 17, false, attached: false);
        Test(15999, 17, false, attached: false);
        Test(16000, 17, true, attached: false);
        Test(16200, 24, true, attached: false);
        Test(16400, 26, true);
        Test(16700, 29, true, paused: true);
        Test(16900, 33, true, restart: 2);
        Test(17100, 35, true, restart: 2);
        Test(17300, 37, false, restart: 2);
        Test(17600, 0, true, load: 2);
        Test(17720, 1, true, load: 2);
        Test(18320, 2, true, load: 2);
        Test(18560, 3, true, load: 2);
        Test(18800, 5, false, load: 2); // The last three increments still fit the sliding second.
        Test(25000, 5, false, attached: false, paused: true, load: 2);
        Test(34999, 5, false, attached: false, load: 2);
        Test(35000, 5, true, attached: false, load: 2);
        budget.Attached(8); // Three drops with the HUD still hidden.
        Test(35120, 8, true, load: 2);
        Test(35240, 9, true, load: 2);
        Test(35360, 12, false, load: 2);
        Console.WriteLine("PASS  Glass load guard, isolated spikes, seek, hidden controls, recovery and next item.");
    }

    private static async Task CheckAsync(PlayerServices app, string clip, string root, string? captures, bool artwork = false)
    {
        var entry = new PlayItem(artwork ? "潮汐以外" : "光影测试  ·  HDR10", clip) { IsTest = true };
        var player = new PlayerWindow(app, artwork ? [entry] : [entry, entry with { Title = "切换测试" }], 0)
        {
            Width = artwork ? 1290 : 1120,
            Height = artwork ? 528 : 630,
            ShowInTaskbar = false,
            ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual
        };
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.Closed += (_, _) => closed.TrySetResult();
        try
        {
            var display = PlayerPerformanceTests.PreparePrimary(player);
            player.Show();
            var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
            var engine = (MpvPlayer)typeof(PlayerWindow).GetProperty("Engine", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(player)!;
            static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            async Task Wait(Func<bool> ready)
            {
                var sw = Stopwatch.StartNew();
                while (!ready())
                {
                    if (sw.Elapsed.TotalSeconds > 8 || ui.ErrorButtons.IsVisible || closed.Task.IsCompleted)
                        throw new TimeoutException($"Video glass unavailable. {player.State.Diagnostics.Renderer}, {player.State.Viewport}.");
                    await Task.Delay(35);
                }
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            }
            await Wait(() => player.State.Started && player.State.Position > (artwork ? 2.1 : .6) && ui.Timeline.IsEnabled);
            Click(ui.Toggle);
            await Wait(() => player.State.Paused && player.State.Viewport.PictureWidth > 0);
            await engine.SetAsync("screenshot-format", "png");
            await engine.SetAsync("screenshot-png-compression", "2");
            async Task<BitmapSource> Shot(string name, bool enabled)
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                await Task.Delay(250);
                var path = Path.Combine(root, name + ".png");
                await engine.CommandAsync("screenshot-to-file", path, "window").WaitAsync(TimeSpan.FromSeconds(6));
                var passes = await engine.GetAsync("vo-passes");
                var options = await engine.GetAsync("glsl-shader-opts");
                if ((passes?.Contains("LovisPlayer video glass") == true) != enabled)
                    throw new InvalidOperationException($"Incorrect GPU pass at {name}. {player.State.Diagnostics.Renderer}, " +
                        $"{player.State.Viewport}, {await engine.GetAsync("glsl-shaders")}, {options}.");
                if (!enabled && (options is { Length: > 0 } && options != "lv_frame=0" ||
                    !string.IsNullOrEmpty(await engine.GetAsync("glsl-shaders"))))
                    throw new InvalidOperationException($"Stale lens at {name}. {options}.");
                using var stream = File.OpenRead(path);
                var bitmap = BitmapFrame.Create(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
                return new FormatConvertedBitmap(bitmap, PixelFormats.Bgr32, null, 0);
            }

            PlayerPerformanceTests.CheckPrimary(player, ui, display);
            if (!LiquidGlass.CanIlluminate(ui) ||
                !player.State.Diagnostics.Renderer.StartsWith("gpu-next", StringComparison.Ordinal))
            {
                await Shot("fallback", false);
                Console.WriteLine("PASS  Video glass fallback. GPU pass unavailable on this configuration.");
                return;
            }

            if (artwork)
            {
                player.Reveal();
                var film = await Shot("film", true);
                SavePreview(film, ui, captures!, "video-glass");
                Click(ui.OptionsButton);
                await Wait(() => ui.Drawer.IsVisible && ui.Drawer.RenderTransform is not TranslateTransform);
                SavePreview(await Shot("panel", true), ui, captures!, "video-drawer");
                return;
            }
            await Wait(() => !ui.FormatBadges.IsVisible && player.State.Position > 0);
            player.Reveal();
            var controls = await Shot("controls", true);
            if (captures != null) SavePreview(controls, ui, captures, "video-chart");
            ui.TopBar.Visibility = ui.Bottom.Visibility = Visibility.Collapsed;
            var hidden = await Shot("hidden", false);
            CheckRegions(hidden, controls, ui, "controls", ui.BackGlass, ui.WindowActions,
                ui.PlaybackGroup, ui.VolumeGroup, ui.MediaGroup, ui.ScreenGroup);
            await CheckScaledBadgesAsync(ui, engine, hidden, Shot);

            // Put both control bands in the letterbox. Only the open drawer
            // crosses the picture. Check its GPU bounds against the WPF layout.
            player.Width = 960;
            player.Height = 750;
            await Wait(() => player.State.Viewport.Top > 0 && Math.Abs(ui.ActualHeight - 750) < 1);
            player.Reveal();
            await Shot("letterbox", false);
            Click(ui.OptionsButton);
            await Wait(() => ui.Drawer.IsVisible && ui.Drawer.RenderTransform is not TranslateTransform);
            var drawer = await Shot("drawer", true);
            LiquidGlass.SetAppearance(ui, GlassAppearance.Lightweight);
            var light = await Shot("lightweight", false);
            CheckRegions(light, drawer, ui, "drawer", ui.Drawer);
            LiquidGlass.SetAppearance(ui, GlassAppearance.Opaque);
            await Shot("opaque", false);
            LiquidGlass.SetAppearance(ui, GlassAppearance.Automatic);
            await Shot("restored", true);
            Click(ui.CloseDrawer);
            await Shot("closed", false);

            // Skip to another queue item while a real lens is attached. Media
            // command cancellation must not remove the next item's renderer state.
            player.Height = 540;
            await Wait(() => player.State.Viewport.Top == 0 && Math.Abs(ui.ActualHeight - 540) < 1);
            player.Reveal();
            await Shot("before-switch", true);
            long load = player.State.LoadId;
            Click(ui.Next);
            await Wait(() => player.State.LoadId != load && player.State.Started && player.State.Position > .3);
            await Shot("after-switch", true);
            var shaders = await engine.GetAsync("glsl-shaders");
            if (shaders?.Split("VideoGlass.glsl").Length != 2)
                throw new InvalidOperationException($"Unexpected shader list after switching. {shaders}.");
            PlayerPerformanceTests.CheckPrimary(player, ui, display);
            Console.WriteLine("PASS  Real GPU video glass, untouched surrounding pixels, resize, letterbox, clean HUD and fallback.");
        }
        finally
        {
            if (!closed.Task.IsCompleted) player.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(12));
        }
    }

    private static async Task CheckScaledBadgesAsync(PlayerOverlay ui, MpvPlayer engine, BitmapSource plain,
        Func<string, bool, Task<BitmapSource>> shot)
    {
        var panel = ui.FormatBadges;
        var children = panel.Children.Cast<UIElement>().ToArray();
        var margin = ui.BadgeSlot.Margin;
        double height = ui.BadgeSlot.MaxHeight;
        try
        {
            // Place both badges on the 600 and 1000 nit labels of the paused
            // reference chart so both regions have measurable high contrast.
            ui.BadgeSlot.MaxHeight = 20;
            ui.BadgeSlot.Margin = new(0, 245, 76, 0);
            panel.Children.Clear();
            // Deliberately use two different corners to catch a hardcoded badge radius.
            var video = new GlassBorder { Kind = GlassKind.Badge, Width = 177, Height = 40, CornerRadius = Corners.SmallRadius };
            var audio = new GlassBorder { Kind = GlassKind.Badge, Width = 175, Height = 40, CornerRadius = Corners.ControlRadius, Margin = new(16, 0, 0, 0) };
            panel.Children.Add(video);
            panel.Children.Add(audio);
            // Hold the badges independently of the normal three-second timeout.
            var hold = new ObjectAnimationUsingKeyFrames();
            hold.KeyFrames.Add(new DiscreteObjectKeyFrame(Visibility.Visible, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            panel.BeginAnimation(UIElement.OpacityProperty, null);
            panel.BeginAnimation(UIElement.VisibilityProperty, hold);
            var frame = await shot("scaled-badges", true);
            var transform = panel.TransformToAncestor(ui.LayerRoot);
            double scale = transform.Transform(new Point(0, 1)).Y - transform.Transform(default).Y;
            double expected = scale * VisualTreeHelper.GetDpi(ui).DpiScaleY;
            var options = (await engine.GetAsync("glsl-shader-opts") ?? "").Split(',', StringSplitOptions.TrimEntries);
            double Parameter(string key)
            {
                var option = options.FirstOrDefault(s => s.StartsWith(key, StringComparison.Ordinal));
                if (option == null || !double.TryParse(option.AsSpan(key.Length), CultureInfo.InvariantCulture, out double value))
                    throw new InvalidOperationException($"Missing video glass parameter {key}.");
                return value;
            }
            if (scale is <= 0 or >= .8 || Math.Abs(Parameter("lv_badge_scale=") - expected) > .0001)
                throw new InvalidOperationException($"Scaled badge DPI mismatch, expected {expected:F4}.");
            if (Parameter("lv_r12=") != video.CornerRadius.TopLeft || Parameter("lv_r13=") != audio.CornerRadius.TopLeft)
                throw new InvalidOperationException("Scaled badge lens radii diverged from their WPF surfaces.");
            if (CheckRegions(plain, frame, ui, "scaled badges", video, audio).Contains(0))
                throw new InvalidOperationException("A scaled format badge did not refract the reference chart.");
        }
        finally
        {
            panel.BeginAnimation(UIElement.VisibilityProperty, null);
            panel.Visibility = Visibility.Collapsed;
            panel.Children.Clear();
            foreach (var child in children) panel.Children.Add(child);
            ui.BadgeSlot.Margin = margin;
            ui.BadgeSlot.MaxHeight = height;
        }
    }

    private static int[] CheckRegions(BitmapSource plain, BitmapSource glass, PlayerOverlay ui, string label,
        params FrameworkElement[] panes)
    {
        int width = plain.PixelWidth, height = plain.PixelHeight;
        if (glass.PixelWidth != width || glass.PixelHeight != height) throw new InvalidOperationException("Video changed size.");
        var dpi = VisualTreeHelper.GetDpi(ui);
        var regions = panes.Select(p =>
        {
            var bounds = p.TransformToAncestor(ui.LayerRoot).TransformBounds(new Rect(p.RenderSize));
            return new Rect(new Point(Math.Round(bounds.Left * dpi.DpiScaleX), Math.Round(bounds.Top * dpi.DpiScaleY)),
                new Point(Math.Round(bounds.Right * dpi.DpiScaleX), Math.Round(bounds.Bottom * dpi.DpiScaleY)));
        }).ToArray();
        int[] changed = new int[regions.Length];
        var a = new byte[width * height * 4];
        var b = new byte[a.Length];
        plain.CopyPixels(a, width * 4, 0);
        glass.CopyPixels(b, width * 4, 0);
        int outside = 0;
        for (int offset = 0; offset < a.Length; offset += 4)
        {
            // Dithering seeds can change when a paused frame is redrawn.
            if (Math.Abs(a[offset] - b[offset]) <= 2 && Math.Abs(a[offset + 1] - b[offset + 1]) <= 2 &&
                Math.Abs(a[offset + 2] - b[offset + 2]) <= 2) continue;
            int x = offset / 4 % width, y = offset / 4 / width;
            int index = 0;
            while (index < regions.Length && !regions[index].Contains(x + .5, y + .5)) index++;
            if (index == regions.Length) outside++;
            else changed[index]++;
        }
        Console.WriteLine($"  {label} {width}×{height}: changed inside [{string.Join(", ", changed)}], outside {outside}.");
        if (outside != 0 || changed.Sum() < 25) throw new InvalidOperationException($"Incorrect {label} refraction region.");
        return changed;
    }

    internal static void SavePreview(BitmapSource picture, PlayerOverlay ui, string folder, string name, int scale = 1)
    {
        var bitmap = new RenderTargetBitmap((int)ui.ActualWidth * scale, (int)ui.ActualHeight * scale,
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        var layer = new DrawingVisual();
        using (var dc = layer.RenderOpen()) dc.DrawImage(picture, new Rect(0, 0, ui.ActualWidth, ui.ActualHeight));
        bitmap.Render(layer);
        bitmap.Render(ui.LayerRoot);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(Path.Combine(folder, name + ".png"));
        encoder.Save(output);
    }
}
