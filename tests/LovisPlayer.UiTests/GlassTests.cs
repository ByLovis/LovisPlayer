using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

internal static partial class Program
{
    // Prove that the compiled lens actually displaces pixels at the rim. An effect
    // silently dropped by the renderer would still produce a plausible tinted panel.
    private static void VerifyLensProfile()
    {
        const int w = 240, h = 56;
        byte[] pixels = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                // Match the expanded source rectangle supplied by the library.
                double row = (y + .5) * (h + 2 * LensEffect.Overscan) / h - LensEffect.Overscan - .5;
                pixels[i] = pixels[i + 1] = pixels[i + 2] = (byte)Math.Clamp(4 * row, 0, 255);
                pixels[i + 3] = 255;
            }
        var chart = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, pixels, w * 4);
        var effect = new LensEffect();
        effect.Shape(new(w, h), h / 2, false);
        var pane = new Border { Width = w, Height = h, Background = new ImageBrush(chart), Effect = effect };
        pane.Measure(new(w, h));
        pane.Arrange(new(0, 0, w, h));
        int[] Read()
        {
            var frame = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            frame.Render(pane);
            frame.CopyPixels(pixels, w * 4, 0);
            return new[] { 0, 9, h / 2, h - 10, h - 1 }.Select(y => (int)pixels[4 * (y * w + w / 2) + 1]).ToArray();
        }
        var initial = Read();
        effect.Illuminate(.5, 0);
        var moved = Read();
        Console.WriteLine($"  Rim/shoulder/center reference 0/36/112/184/220 · lens {string.Join('/', initial)} · light {string.Join('/', moved)}.");
        if (initial[0] > 8 || initial[1] < 45 || Math.Abs(initial[2] - 112) > 24 ||
            initial[3] >= 150 || initial[4] - initial[3] < 20 ||
            moved[0] - initial[0] < 10 || Math.Abs(initial[2] - moved[2]) > 1)
            throw new TestFailure("Unexpected refraction profile or a missing pixel shader.");
        // The top rim has a constant source colour across this row. The glint should
        // still reach 18 DIP along it, but end before 40 DIP across or 30 DIP up.
        int RimAt(int dx) => pixels[4 * (w / 2 + dx) + 1];
        if (RimAt(18) - initial[0] < 7 || Math.Abs(RimAt(40) - initial[0]) > 1)
            throw new TestFailure("The horizontal pointer glint did not match the reduced halo.");
        effect.Illuminate(.5, -30d / h);
        if (Math.Abs(Read()[0] - initial[0]) > 1)
            throw new TestFailure("A distant pointer still lights the top rim.");
        effect.Dim();
        // The chart's disconnected visual has no presentation source to drive
        // layout. Arrange a fresh input so RenderTargetBitmap cannot reuse it.
        pane = new Border { Width = w, Height = h, Background = Brushes.DimGray, Effect = effect };
        pane.Measure(new(w, h));
        pane.Arrange(new(0, 0, w, h));
        Read();
        var uniform = Enumerable.Range(0, w * h)
            .Where(i => i % w == w / 2 || i / w == h / 2)
            .Select(i => (int)pixels[4 * i + 1]).ToArray();
        int spread = uniform.Max() - uniform.Min();
        if (spread > 1)
            throw new TestFailure($"Idle glass added a rim to a flat background ({spread} levels).");
        Console.WriteLine($"  Idle lens, solid input · edge-to-centre difference {spread}.");
    }

    private static async Task VerifyBackgroundRefractionAsync(MainWindow shell)
    {
        // Use a real projected pane, including the shared cached title strip,
        // final finish and rounded clip. Only the pixels *outside* the search
        // control change. A tint, cursor glint or internal-only crop cannot pass.
        var pane = shell.SearchBorder;
        var surface = Descendants<BackdropSurface>(shell.Page.Spotlight!).Single();
        shell.PageLight.Extinguish(immediate: true);
        double top = pane.TranslatePoint(default, surface).Y;
        var test = new Grid { Background = Brushes.DarkSlateGray, IsHitTestVisible = false };
        var band = new Border
        {
            VerticalAlignment = VerticalAlignment.Top,
            Height = LensEffect.Overscan - 2,
            Margin = new Thickness(0, top - LensEffect.Overscan, 0, 0)
        };
        test.Children.Add(band);
        surface.Children.Add(test);
        try
        {
            async Task<int[]> Sample(Brush color)
            {
                band.Background = color;
                await Idle(shell);
                var location = pane.TranslatePoint(default, shell);
                int width = (int)Math.Ceiling(shell.ActualWidth * 2);
                int height = (int)Math.Ceiling((location.Y + pane.ActualHeight) * 2);
                var image = new RenderTargetBitmap(width, height, 192, 192, PixelFormats.Pbgra32);
                image.Render(shell);
                int x = (int)Math.Round((location.X + pane.ActualWidth * .61) * 2);
                int y = (int)Math.Round(location.Y * 2);
                int[] values = new int[42];
                byte[] pixels = new byte[values.Length * 4];
                image.CopyPixels(new Int32Rect(x, y, 1, values.Length), pixels, 4, 0);
                for (int i = 0; i < values.Length; i++) values[i] = pixels[i * 4 + 1];
                return values;
            }
            var dark = await Sample(Brushes.Black);
            var bright = await Sample(Brushes.White);
            var difference = bright.Zip(dark, (a, b) => Math.Abs(a - b)).ToArray();
            int edge = difference.Take(4).Max(), center = difference.Skip(28).Max();
            Console.WriteLine($"  Stationary search glass · external band response {edge} at rim, {center} at center.");
            if (edge < 16 || center > 2)
                throw new TestFailure("The lens did not fold adjacent background into its rim, or leaked it into the label.");
        }
        finally { surface.Children.Remove(test); }
    }

    private static void CheckShellAlignment(MainWindow shell)
    {
        // Test actual coordinates after WPF layout and device rounding, including
        // the narrow navigation column. The title, quick actions and sidebar toggle share a guide.
        double Left(FrameworkElement element) => element.TranslatePoint(default, shell).X;
        double Right(FrameworkElement element) => element.TranslatePoint(new(element.ActualWidth, 0), shell).X;
        double Top(FrameworkElement element) => element.TranslatePoint(default, shell).Y;
        var title = Descendants<TextBlock>(shell.Page).First(t => t.Text == "连接你的媒体库");
        var actions = Descendants<TilePanel>(shell.Page).First();
        var offsets = new[]
        {
            Left(shell.SidebarGlass) - Left(title), Left(shell.SidebarGlass) - Left(actions),
            Left(shell.HistoryGlass) - Right(shell.SidebarGlass) - 12, Top(shell.HistoryGlass) - Top(shell.SidebarGlass),
            Right(shell.WindowGlass) - Right(actions), Top(shell.NavigationGlass) - Top(shell.SearchBorder)
        };
        Console.WriteLine($"  Alignment · {shell.ActualWidth:F0} DIP · max edge offset {offsets.Max(Math.Abs):F2} DIP.");
        if (offsets.Any(x => Math.Abs(x) > 1.5) || shell.HistoryGlass.Radius > 12 || shell.SidebarGlass.Radius != shell.HistoryGlass.Radius ||
            shell.NavigationGlass.Radius > 16 || shell.SearchBorder.Radius > 12)
            throw new TestFailure("The toolbar, navigation and content guides diverged.");
        foreach (string brush in new[] { "Canvas", "Surface", "Lift", "Highlight", "LibraryBackdrop" })
        {
            var paints = Application.Current.FindResource(brush) switch
            {
                SolidColorBrush solid => new[] { solid.Color },
                GradientBrush gradient => gradient.GradientStops.Select(s => s.Color).ToArray(),
                _ => throw new TestFailure("Unrecognized surface material.")
            };
            foreach (var color in paints)
                if (Math.Max(color.R, Math.Max(color.G, color.B)) - Math.Min(color.R, Math.Min(color.G, color.B)) > 4)
                    throw new TestFailure($"The {brush} surface acquired a color cast.");
        }
    }

    private static void CheckWhiteIndicators(MainWindow shell, PlayerServices services)
    {
        static Color Solid(Brush brush) => brush is SolidColorBrush solid
            ? solid.Color : throw new TestFailure("Expected a solid indicator brush.");
        var accent = Solid(Ui.ColorOf("Accent"));
        if (accent is not { R: 255, G: 255, B: 255, A: >= 224 and < 255 } ||
            Solid(Ui.ColorOf("AccentLight")) != Colors.White)
            throw new TestFailure("White track and highlight colors should stay neutral.");
        var brand = (DrawingImage)Application.Current.FindResource("Brand");
        var ticket = (GeometryDrawing)((DrawingGroup)brand.Drawing).Children[0];
        var ink = Solid(ticket.Brush);
        var category = Descendants<Button>(shell.Page).Single(b => AutomationProperties.GetItemStatus(b) == "当前分类");
        var labels = ((StackPanel)category.Content).Children.OfType<TextBlock>().ToArray();
        if (ink != Color.FromRgb(255, 85, 39) || ink != Solid(Ui.ColorOf("BrandAccent")) ||
            labels.Length != 2 || Solid(labels[0].Foreground) != ink || Solid(labels[1].Foreground) != Solid(Ui.ColorOf("Text")))
            throw new TestFailure("Only the selected category icon should use the ticket color.");

        var toggle = Descendants<CheckBox>(shell.Page).Single(c => AutomationProperties.GetName(c) == "首页隐藏已看影片");
        if (toggle.Template.FindName("Track", toggle) is not Border track ||
            toggle.Template.FindName("Thumb", toggle) is not Ellipse thumb)
            throw new TestFailure("Missing settings switch track or thumb.");
        var initial = toggle.IsChecked;
        toggle.IsChecked = false;
        if (thumb.HorizontalAlignment != HorizontalAlignment.Left ||
            Solid(track.Background) is not { R: 255, G: 255, B: 255, A: > 0 and < 64 } ||
            Solid(thumb.Fill) is not { R: 255, G: 255, B: 255, A: >= 128 })
            throw new TestFailure("The off switch lost its light thumb or translucent track.");
        toggle.IsChecked = true;
        if (thumb.HorizontalAlignment != HorizontalAlignment.Right || Solid(track.Background) != accent ||
            Solid(thumb.Fill) is not { R: < 64, G: < 64, B: < 64, A: 255 })
            throw new TestFailure("The on switch needs a dark thumb on the white accent.");
        toggle.IsChecked = initial;

        var progress = Poster.ProgressBar(.5);
        if (Solid(progress.Background) is not { R: 0, G: 0, B: 0, A: >= 96 and < 255 } ||
            Solid(progress.Children.OfType<Border>().Single().Background) != accent)
            throw new TestFailure("White progress needs a dark track on bright posters.");

        // Restore a non-first item without starting timers or fetching artwork.
        var page = new MainWindow.PageContent { FeaturedId = "b" };
        var carousel = new FeaturedCarousel(shell, shell.Scroller, page, new MainWindow.SpotlightStage(new()),
            [new() { Id = "a", Name = "A" }, new() { Id = "b", Name = "B" }], services.Art,
            _ => null, _ => new Grid(), _ => { }, _ => { }, CancellationToken.None);
        carousel.Measure(new(900, 400));
        carousel.Arrange(new(0, 0, 900, 400));
        var idle = (Border)FindButtons(carousel, "推荐 1，A").Single().Content;
        var current = FindButtons(carousel, "推荐 2，B").Single();
        var marker = Descendants<Border>(carousel).Single(b => b.RenderTransform is TranslateTransform);
        var center = marker.TranslatePoint(new(marker.ActualWidth / 2, marker.ActualHeight / 2), current);
        if (AutomationProperties.GetItemStatus(current) != "当前推荐" || marker.IsHitTestVisible ||
            Math.Abs(center.X - current.ActualWidth / 2) > 1 || idle.ActualWidth <= idle.ActualHeight ||
            marker.ActualHeight <= idle.ActualHeight || Solid(marker.Background) != accent ||
            Solid(idle.Background) is not { R: 255, G: 255, B: 255, A: > 0 and < 128 })
            throw new TestFailure("The brighter, thicker carousel marker must align with the current recommendation.");
        Console.WriteLine("PASS  Brand-colored selection icon, neutral label, white switch, poster progress and carousel selection.");
    }

    private static async Task GlassAsync()
    {
        VerifyLensProfile();
        var dir = Directory.CreateTempSubdirectory("LovisPlayer-glass-");
        try
        {
            using var services = new PlayerServices(dir.FullName, new HttpClient(new LibraryHandler()));
            var shell = new MainWindow(services)
            {
                Left = -24000,
                Top = -24000,
                ShowInTaskbar = false,
                ShowActivated = false,
                Width = 1290,
                Height = 838,
                WindowStartupLocation = WindowStartupLocation.Manual
            };
            try
            {
                shell.Show();
                await Idle(shell);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                foreach (var width in new[] { 892, 1070, 1290 })
                {
                    shell.Width = width;
                    await Idle(shell);
                    CheckShellAlignment(shell);
                }
                var cover = Descendants<Image>(shell.Page.Spotlight!).Single();
                var panes = Descendants<LiquidGlass>(shell).Where(p => p.IsVisible).ToArray();
                bool hardware = (RenderCapability.Tier >> 16) >= 2 && RenderCapability.IsPixelShaderVersionSupported(2, 0)
                    && !SystemParameters.HighContrast && !SystemParameters.IsRemoteSession;
                int count = panes.Count(pane => pane.IsRefracting);
                Console.WriteLine($"  Render tier {RenderCapability.Tier >> 16} · {count}/{panes.Length} refracting.");
                if (cover.ActualWidth < 1200 || cover.ActualHeight < 350 || cover.Source == null ||
                    panes.Any(p => !p.IsConnected) || (hardware ? count < 5 : count != 0))
                    throw new TestFailure("Missing full-width artwork, fallback, or glass projection.");
                if (hardware) await VerifyBackgroundRefractionAsync(shell);
                var slot = shell.SearchBorder.TranslatePoint(default, shell);
                foreach (var mode in new[] { GlassAppearance.Lightweight, GlassAppearance.Opaque, GlassAppearance.Automatic })
                {
                    LiquidGlass.SetAppearance(shell, mode);
                    await Idle(shell);
                    if (panes.Any(p => p.IsRefracting) != (mode == GlassAppearance.Automatic && hardware) ||
                        (shell.SearchBorder.TranslatePoint(default, shell) - slot).Length > .01)
                        throw new TestFailure("Appearance changes altered layout or left an active shader.");
                }
                shell.Hide();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (panes.Any(p => p.IsConnected || p.IsRefracting))
                    throw new TestFailure("Hidden library retained active glass resources.");
                shell.Show();
                await Idle(shell);
                if (panes.Count(p => p.IsRefracting) != count)
                    throw new TestFailure("Restored library did not reattach glass.");
                await ClickAsync(shell, "设置");
                await ClickAsync(shell, "媒体库");
                CheckWhiteIndicators(shell, services);
                var selector = Descendants<ComboBox>(shell.Page).Single(c => c.Items.Contains("轻量透光"));
                selector.SelectedIndex = 2;
                await Idle(shell);
                if (services.Settings.Appearance != GlassAppearance.Opaque || LiquidGlass.GetAppearance(shell) != GlassAppearance.Opaque ||
                    new SettingsStore(dir.FullName).Value.Appearance != GlassAppearance.Opaque)
                    throw new TestFailure("Glass preference was not applied or persisted.");
                selector.SelectedIndex = 0;
                await ClickAsync(shell, "首页");
                if (hardware && !shell.SearchBorder.IsRefracting)
                    throw new TestFailure("Switching sections lost the glass backdrop.");
                Console.WriteLine("PASS  Lens profile, settings, navigation, hidden resource release and restored projection.");
            }
            finally { shell.Close(); }
        }
        finally { dir.Delete(recursive: true); }
    }
}
