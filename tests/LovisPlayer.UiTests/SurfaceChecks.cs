using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

internal static partial class Program
{
    private static async Task SurfaceChecksAsync(bool measure = false, bool sidebarOnly = false)
    {
        var root = Directory.CreateTempSubdirectory("LovisPlayer-surfaces-");
        try
        {
            var handler = new LibraryHandler { WithRecommendations = true };
            handler.UseTitleArt();
            using var updates = new UpdateFeed();
            using var services = new PlayerServices(root.FullName, new HttpClient(handler), updatesHttp: updates.Client());
            var server = LibraryHandler.CreateSource();
            services.Settings.Sources.Add(server);
            services.Select(server);
            var shell = new MainWindow(services)
            {
                Width = 1290,
                Height = 838,
                Left = -24000,
                Top = -24000,
                WindowStartupLocation = WindowStartupLocation.Manual,
                ShowInTaskbar = false,
                ShowActivated = false
            };
            try
            {
                shell.Show();
                await Idle(shell);
                await Until(() => shell.Page.FeaturedId != null && Posters(shell) >= 3);
                var carousel = Descendants<FeaturedCarousel>(shell.Page).Single();
                await Until(() => carousel.CurrentCover is BitmapSource);
                if (sidebarOnly)
                {
                    await Task.Delay(520);
                    await VerifySidebarAsync(shell, carousel, root.FullName, record: _captures != null);
                    if (_captures == null) await MeasureSidebarAsync(shell);
                    return;
                }
                if (measure)
                {
                    await MeasureLibraryMotionAsync(shell);
                    return;
                }
                await VerifyPointerAsync(shell);
                await VerifyMovingCoverAsync(shell, carousel);
                await VerifyResponsiveBackdropAsync(shell, carousel);
                await VerifySidebarAsync(shell, carousel, root.FullName);
                await VerifyVersionSettingsAsync(shell, root.FullName, services, server);
                await VerifyFloatingHeaderAsync(shell);
                await VerifySubtitleSettingsAsync(shell, root.FullName);
                await VerifySettingsCatalogAsync(shell, root.FullName);
                await VerifyUpdateSettingsAsync(shell, root.FullName, updates);
            }
            finally { shell.Close(); }
            await VerifyUpdateStartupAsync(root.FullName, updates);
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task VerifyPointerAsync(MainWindow shell)
    {
        if (shell.Footer.Children.Count != 1 || !FindButtons(shell.Footer, "设置").Any() ||
            Text(shell.NavigationGlass, "测试用户") || Text(shell.NavigationGlass, "集成测试"))
            throw new TestFailure("Private profile information remained on the navigation rail.");
        var light = shell.PageLight;
        var cursor = new Point(739, 496);
        RenderTargetBitmap Render(double scale = 1)
        {
            var image = new RenderTargetBitmap((int)(800 * scale), (int)(560 * scale),
                96 * scale, 96 * scale, PixelFormats.Pbgra32);
            image.Render(light);
            return image;
        }
        static int AlphaAt(RenderTargetBitmap image, Point point)
        {
            double scale = image.DpiX / 96;
            byte[] pixel = new byte[4];
            image.CopyPixels(new Int32Rect((int)(point.X * scale), (int)(point.Y * scale), 1, 1), pixel, 4, 0);
            return pixel[3];
        }
        if (light.IsHitTestVisible || light.InputHitTest(cursor) != null || AlphaAt(Render(), cursor) != 0)
            throw new TestFailure("Idle light paints or captures pointer input.");
        if (!LiquidGlass.CanIlluminate(light)) return;

        // Deliberately use the space between the hero and the shelves.
        light.Track(new Point(100, 200));
        light.Track(cursor);
        await Task.Delay(210);
        foreach (double scale in new[] { 1, 1.5, 2 })
        {
            var image = Render(scale);
            int center = AlphaAt(image, cursor);
            int side = AlphaAt(image, new(cursor.X + 36, cursor.Y));
            int below = AlphaAt(image, new(cursor.X, cursor.Y + 36));
            if (center is < 12 or > 45 || side <= 0 || side >= center || Math.Abs(side - below) > 1 ||
                AlphaAt(image, new(cursor.X + 55, cursor.Y)) != 0 || AlphaAt(image, new(cursor.X, cursor.Y - 55)) != 0 ||
                AlphaAt(image, new(100, 200)) != 0)
                throw new TestFailure($"Pointer bloom escaped its 54 DIP radius at {scale:P0} ({center}/{side}/{below}).");
        }
        await CaptureAsync(shell, "light", 0);
        var pane = shell.HistoryGlass;
        var aboveGap = pane.TranslatePoint(new Point(pane.ActualWidth * .48, pane.ActualHeight + 12), light);
        light.Track(aboveGap);
        await Task.Delay(200);
        var reflection = Descendants<Border>(pane).FirstOrDefault(b => b.BorderBrush is RadialGradientBrush);
        if (reflection?.Opacity is not > .9 || reflection.BorderBrush is not RadialGradientBrush glint ||
            reflection.Background is not RadialGradientBrush { RadiusX: 36, RadiusY: 21 } ||
            glint is not { RadiusX: 27, RadiusY: 20 } ||
            glint.Center.Y < pane.ActualHeight)
            throw new TestFailure("A pointer in the gap should already reflect along the nearby edge.");
        await CaptureAsync(shell, "pointer", 0);
        light.Extinguish();
        await Task.Delay(305);
        if (reflection.Opacity != 0) throw new TestFailure("A glint remained after leaving the window.");
        if (AlphaAt(Render(), aboveGap) != 0) throw new TestFailure("Pointer bloom remained on mouse leave.");
        LiquidGlass.SetAppearance(shell, GlassAppearance.Opaque);
        light.Track(cursor);
        await Idle(shell);
        if (AlphaAt(Render(), cursor) != 0) throw new TestFailure("The opaque mode retained the pointer highlight.");
        LiquidGlass.SetAppearance(shell, GlassAppearance.Automatic);
        await Idle(shell);
        Console.WriteLine("PASS  Transparent idle, 54 DIP pointer bloom at 100/150/200%, local reflection, input pass-through and release.");
    }

    private static async Task VerifyMovingCoverAsync(MainWindow shell, FeaturedCarousel carousel)
    {
        bool glass = shell.NavigationGlass.IsRefracting;
        var stage = Descendants<BackdropSurface>(carousel).Single();
        var detail = FindButtons(carousel, "查看详情").Single();
        var slot = detail.TranslatePoint(default, carousel);
        var pager = carousel.Children.OfType<LiquidGlass>().Single();
        void Check()
        {
            if (FindButtons(carousel, "查看详情").Single() != detail ||
                (detail.TranslatePoint(default, carousel) - slot).Length > .1)
                throw new TestFailure("Details moved while the title changed.");
            if (!glass) return;
            VerifyCoverLens(shell.NavigationGlass, stage);
            VerifyCoverLens(Descendants<LiquidGlass>(detail).Single(), stage);
            VerifyCoverLens(pager, stage);
        }
        Check();
        if (glass) VerifyRailTint(shell, bright: false);
        Fire(FindButtons(carousel, "下一个推荐").Single());
        await Until(() => shell.Page.FeaturedId == "Movie-2");
        await Idle(shell);
        Check();
        await Task.Delay(150);
        Check();
        await CaptureAsync(shell, "slide-between", 0);
        await Task.Delay(420);
        Check();
        if (glass) VerifyRailTint(shell, bright: true);
        await CaptureAsync(shell, "slide-bright", 0);
        if (glass) VerifyActionTint(shell, detail, pager, bright: true);
        await ClickAsync(shell, "上一个推荐");
        await Until(() => shell.Page.FeaturedId == "Movie-1");
        await Task.Delay(550);
        if (glass) VerifyActionTint(shell, detail, pager, bright: false);
        foreach (int y in new[] { 25, 130, 60, 0 })
        {
            shell.Scroller.ScrollToVerticalOffset(y);
            await Idle(shell);
            Check();
        }
        if (stage.Covers.Children.Count != 1 || stage.Covers.Children[0] is not BackdropImage { Source: BitmapSource })
            throw new TestFailure("The carousel retained the outgoing cover.");
        Console.WriteLine("PASS  Stable buttons, one shared cover during pan and crossfade, four viewport offsets.");
    }

    private static void VerifyCoverLens(LiquidGlass pane, BackdropSurface stage)
    {
        var brush = Descendants<Border>(pane).Select(b => b.Background).OfType<VisualBrush>().FirstOrDefault();
        var sample = new Rect(pane.TranslatePoint(default, stage), pane.RenderSize);
        sample.Inflate(LensEffect.Overscan, LensEffect.Overscan);
        if (!pane.IsRefracting || brush?.Visual != stage || (brush.Viewbox.TopLeft - sample.TopLeft).Length > 1 ||
            brush.Viewbox.Size != sample.Size)
            throw new TestFailure($"The {pane.Kind} lens lost the shaded cover or its crop.");
    }

    // Compare the actual hero and a second render at exactly the same points
    // with the action and pager removed. Both strips are free of text/icons.
    private static void VerifyActionTint(MainWindow shell, Button detail, LiquidGlass pager, bool bright)
    {
        var button = detail.TranslatePoint(default, shell);
        var strip = pager.TranslatePoint(default, shell);
        var actionSlice = new Int32Rect((int)button.X + 6, (int)button.Y + 11, 12, 22);
        var pagerSlice = new Int32Rect((int)strip.X + 16, (int)strip.Y + 7, (int)pager.ActualWidth - 32, 4);
        (double Action, double Pager) Sample()
        {
            var image = new RenderTargetBitmap((int)shell.ActualWidth, pagerSlice.Y + 16, 96, 96, PixelFormats.Pbgra32);
            image.Render(shell);
            double Luma(Int32Rect area)
            {
                var data = new byte[area.Width * area.Height * 4];
                image.CopyPixels(area, data, area.Width * 4, 0);
                double sum = 0;
                for (int i = 0; i < data.Length; i += 4)
                    sum += .2126 * data[i + 2] + .7152 * data[i + 1] + .0722 * data[i];
                return sum / (area.Width * area.Height);
            }
            return (Luma(actionSlice), Luma(pagerSlice));
        }

        var glass = Sample();
        double actionOpacity = detail.Opacity, pagerOpacity = pager.Opacity;
        (double Action, double Pager) cover;
        try
        {
            detail.Opacity = pager.Opacity = 0;
            cover = Sample();
        }
        finally
        {
            detail.Opacity = actionOpacity;
            pager.Opacity = pagerOpacity;
        }
        Console.WriteLine($"  {(bright ? "Snow" : "Night")} · details {glass.Action:F1} on {cover.Action:F1}, pager {glass.Pager:F1} on {cover.Pager:F1}.");
        // The dark plate must stay discernible at night. Snow must not turn
        // it into a bright patch or erase the shaded image behind the pager.
        if (glass.Action - cover.Action is < -4 or > 22 || glass.Pager - cover.Pager is < -15 or > 24 ||
            (bright ? glass.Pager < 42 : glass.Action < 23 || glass.Pager < 23))
            throw new TestFailure("Hero glass bypassed the cover's contrast treatment.");
    }

    private static void VerifyRailTint(MainWindow shell, bool bright)
    {
        // Compare text-free regions of the navigation pane and its adjacent
        // gutter on the two fixed offline covers. Sample only the upper left.
        const int width = 252, height = 280;
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(shell);
        var pixels = new byte[width * height * 4];
        bitmap.CopyPixels(pixels, 4 * width, 0);
        double Luma(int left, int right)
        {
            double total = 0;
            for (int y = 138; y < 274; y++)
                for (int x = left; x < right; x++)
                {
                    int p = (y * width + x) * 4;
                    total += .2126 * pixels[p + 2] + .7152 * pixels[p + 1] + .0722 * pixels[p];
                }
            return total / ((right - left) * (274 - 138));
        }
        double pane = Luma(173, 201), gutter = Luma(230, 247);
        Console.WriteLine($"  {(bright ? "Snow" : "Night")} cover · rail {pane:F1}, gutter {gutter:F1}.");
        if (pane - gutter is < -2 or > 16 || (bright ? pane is < 33 or > 53 : pane is < 18 or > 31))
            throw new TestFailure("The sidebar lost the backdrop's shading or no longer transmits the artwork.");
    }

    private static async Task VerifyResponsiveBackdropAsync(MainWindow shell, FeaturedCarousel carousel)
    {
        var stage = Descendants<BackdropSurface>(carousel).Single();
        var viewport = shell.Scroller;
        var lens = shell.SidebarGlass;
        var panes = new[] { lens, shell.HistoryGlass, shell.SearchBorder, shell.WindowGlass };
        var padding = new Vector(LensEffect.Overscan, LensEffect.Overscan);
        double maxError = 0;
        foreach (int width in new[] { 1321, 1071, 1070, 1069, 893, 852, 1068, 1073, 1413, 1290 })
        {
            shell.Width = width;
            await Idle(shell);
            var start = stage.TranslatePoint(default, viewport);
            var end = stage.TranslatePoint(new Point(stage.ActualWidth, 0), viewport);
            var play = Descendants<Button>(carousel).First(button =>
                button.Style == Application.Current.FindResource("SpotlightPlay"));
            double x = play.TranslatePoint(default, lens).X;
            maxError = Math.Max(maxError, new[] { Math.Abs(start.X), Math.Abs(end.X - viewport.ActualWidth),
                Math.Abs(start.Y), Math.Abs(x) }.Max());
            if (maxError > 1.25)
                throw new TestFailure($"Backdrop edge or play action shifted at {width}: {start}, {end}, {x}, {viewport.ActualWidth}.");
            if (!lens.IsRefracting) continue;
            var projections = panes.Select(pane => Descendants<Border>(pane).Select(x => x.Background).OfType<VisualBrush>().Single())
                .ToArray();
            if (projections[0].Visual is not Border { Background: VisualBrush underlay } strip ||
                projections.Any(b => b.Visual != strip) || underlay.Visual != viewport ||
                underlay.Viewbox.Size != new Size(viewport.ActualWidth, shell.ChromeHeader.ActualHeight) ||
                strip.ActualWidth != viewport.ActualWidth ||
                panes.Zip(projections).Any(p =>
                    (p.Second.Viewbox.TopLeft + padding - p.First.TranslatePoint(default, viewport)).Length > 1))
                throw new TestFailure($"Stale title bar projection after resizing the page to {width}.");
        }
        Console.WriteLine($"PASS  Cover, shared title bar and action alignment over 10 resizes, max error {maxError:F2} DIP.");
    }

    private static async Task VerifyVersionSettingsAsync(MainWindow shell, string path, PlayerServices app, LibrarySource server)
    {
        async Task CheckSession(string id, string expected, string? manual = null)
        {
            var item = PlayItem.FromEmby(server, new MediaItem { Id = id }) with { Version = manual };
            await using var session = new MediaSession(app, item);
            await session.PrepareAsync(CancellationToken.None);
            if (session.Ticket?.Source.Id != expected ||
                !session.Ticket.Media.Address.Query.Contains("MediaSourceId=" + expected, StringComparison.Ordinal))
                throw new TestFailure($"Playback failed to resolve the {expected} version for {id}.");
        }

        await ClickAsync(shell, "查看详情");
        var page = shell.Page;
        ComboBox Picker(string name) => Descendants<ComboBox>(shell.Page)
            .Single(c => AutomationProperties.GetName(c) == name);
        var editions = Picker("播放版本");
        if (shell.NavigationGlass.IsRefracting)
        {
            var stage = Descendants<BackdropSurface>(page).Single();
            foreach (string picker in new[] { "播放版本", "播放音频", "播放字幕" })
                VerifyCoverLens(Descendants<LiquidGlass>(Picker(picker)).Single(), stage);
        }
        if (editions.SelectedIndex != 0 || !editions.Text.Contains("18 Mbps"))
            throw new TestFailure("Server order or version bitrate is missing.");
        async Task Set(MediaVersionPreference preference)
        {
            await ClickAsync(shell, "设置");
            await InvokeAsync(shell, FindButtons(shell.Page, "播放").Single());
            var choice = Picker("版本选择偏好");
            choice.SelectedIndex = (int)preference;
            await Idle(shell);
            if (new SettingsStore(path).Value.VersionPreference != preference)
                throw new TestFailure("Version preference failed to persist.");
            if (preference == MediaVersionPreference.LowestBitrate)
            {
                var limit = Picker("读取缓存上限");
                var preload = Descendants<CheckBox>(shell.Page).Single(c => AutomationProperties.GetName(c) == "预载下一集");
                if (preload.IsChecked != false) throw new TestFailure("Preload must be opt-in.");
                int original = limit.SelectedIndex;
                limit.SelectedIndex = 0;
                preload.IsChecked = true;
                if (new SettingsStore(path).Value.Player is not { PreloadNextEpisode: true, BufferMb: 256 })
                    throw new TestFailure("Preload and cache budget failed to persist.");
                await CaptureAsync(shell, "playback-options");
                preload.IsChecked = false;
                limit.SelectedIndex = original;
            }
            await InvokeAsync(shell, shell.BackButton);
            if (shell.Page != page || Picker("播放版本") != editions)
                throw new TestFailure("Switching preference evicted the current detail page.");
        }
        await Set(MediaVersionPreference.LowestBitrate);
        if (editions.SelectedIndex != 1 || !editions.Text.Contains("6 Mbps") || !Text(page, "H.264"))
            throw new TestFailure("The lower bitrate was not reflected in the restored detail.");
        await CheckSession("Movie-1", "alternate");
        await CheckSession("Episode-1", "alternate");
        await CheckSession("Episode-2", "source-2");
        await CaptureAsync(shell, "low-bitrate");
        await Set(MediaVersionPreference.HighestBitrate);
        if (editions.SelectedIndex != 0) throw new TestFailure("The higher bitrate was not selected.");
        await CheckSession("Episode-1", "source-1");
        await CheckSession("Movie-1", "alternate", manual: "alternate");
        if (app.Settings.VersionChoices.Count != 0)
            throw new TestFailure("Automatic selection or playback alone changed version memory.");
        editions.SelectedIndex = 1;
        if (new SettingsStore(path).Value.VersionChoices.Count != 1)
            throw new TestFailure("The explicit movie version was not saved.");
        await Set(MediaVersionPreference.ServerOrder);
        if (editions.SelectedIndex != 1 || page.VersionId != "alternate")
            throw new TestFailure("A manual choice was lost on navigation.");
        await CheckSession("Movie-1", "alternate");
        await CheckSession("Movie-1", "source-1", manual: "source-1");
        await CheckSession("Episode-1", "source-1");
        Console.WriteLine("PASS  Server order, low/high bitrate, visible metadata, per-item playback sessions, settings persistence and manual selection.");
    }

    private static async Task VerifySubtitleSettingsAsync(MainWindow shell, string path)
    {
        await ClickAsync(shell, "设置");
        await InvokeAsync(shell, FindButtons(shell.Page, "音轨与字幕").Single());
        Slider Range(string name) => Descendants<Slider>(shell.Page).Single(s => AutomationProperties.GetName(s) == name);
        var primary = Range("主字幕位置");
        var secondary = Range("第二字幕位置");
        if (primary.IsKeyboardFocusWithin || secondary.IsKeyboardFocusWithin)
            throw new TestFailure("Offscreen slider unexpectedly acquired focus.");
        primary.Value = 72;
        secondary.Value = 18;
        await Idle(shell);
        var saved = new SettingsStore(path).Value.Player;
        if (saved.SubtitlePosition != 72 || saved.SecondarySubtitlePosition != 18)
            throw new TestFailure("Focus-free subtitle edits were not saved.");
        Console.WriteLine("PASS  Accessible subtitle position sliders persist independently without pointer capture.");
    }

    private static async Task VerifyFloatingHeaderAsync(MainWindow shell)
    {
        await ClickAsync(shell, "首页");
        await InvokeAsync(shell, FindButtons(shell.Page, "查看全部").Last());
        await InvokeAsync(shell, FindButtons(shell.Page, "星环观测站").First());
        await Until(() => shell.Page.Episodes != null);
        var row = shell.Page.Episodes!.Value.Shelf;
        var first = Descendants<Button>(row).Single(b => AutomationProperties.GetPositionInSet(b) == 1);
        await InvokeAsync(shell, first);
        await Until(() => shell.Page.Episodes != null);
        shell.Height = 612;
        await Idle(shell);
        var current = Descendants<Button>(shell.Page.Episodes!.Value.Shelf)
            .Single(b => AutomationProperties.GetPositionInSet(b) == 1);
        var watched = FindButtons(shell.Page, "观看状态").Single();
        Fire(watched);
        await Until(() => watched.IsEnabled && AutomationProperties.GetItemStatus(current) == "已观看");
        current.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.MouseEnterEvent });
        await CaptureAsync(shell, "episode-active");
        current.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.MouseLeaveEvent });
        shell.Scroller.ScrollToVerticalOffset(156);
        await Idle(shell);
        if (shell.Scroller.VerticalOffset < 120 || shell.Breadcrumb.IsVisible ||
            shell.ChromeHeader.Background is not SolidColorBrush { Color.A: 0 })
            throw new TestFailure("The flat header obscures the scrolling artwork.");
        // Free space in the header must show the same actual pixels as the viewport.
        int Compare()
        {
            byte[] Read(Visual layer)
            {
                var snap = new RenderTargetBitmap(1290, 612, 96, 96, PixelFormats.Pbgra32);
                snap.Render(layer);
                byte[] bytes = new byte[32 * 10 * 4];
                snap.CopyPixels(new Int32Rect(440, 27, 32, 10), bytes, 32 * 4, 0);
                return bytes;
            }
            var view = Read(shell.Scroller);
            var frame = Read(shell);
            return view.Zip(frame, (a, b) => Math.Abs(a - b)).Max();
        }
        int difference = Compare();
        if (difference > 2) throw new TestFailure($"The scrolled header added a visible strip: {difference}.");
        await CaptureAsync(shell, "episode-scroll");
        if (SystemParameters.WheelScrollLines != 0)
        {
            var start = shell.Scroller.VerticalOffset;
            var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, Mouse.MouseWheelDeltaForOneLine)
            { RoutedEvent = Mouse.MouseWheelEvent };
            shell.ChromeHeader.RaiseEvent(wheel);
            await Until(() => !shell.Scroller.IsAnimating && shell.Scroller.VerticalOffset < start);
            if (!wheel.Handled) throw new TestFailure("The title strip swallowed a wheel event.");
            shell.Scroller.ScrollToVerticalOffset(start);
            await Idle(shell);
        }
        Console.WriteLine($"PASS  Scroll-through at {shell.Scroller.VerticalOffset:F0} DIP, exposed header vs. viewport difference {difference}.");
    }
}
