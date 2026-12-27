using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

internal static partial class Program
{
    private static TitleArt? Heading(MainWindow shell) =>
        shell.Page.Spotlight is { } hero ? Descendants<TitleArt>(hero).LastOrDefault() : null;

    private static async Task ReportLogoAsync(MainWindow shell, string location)
    {
        var title = Heading(shell);
        if (title == null) Console.WriteLine($"  {location} · no tagged title art, text heading.");
        else
        {
            await Until(() => title.Settled, () => $"Title art timeout on {location}.");
            Console.WriteLine(title.Graphic is { } art ? $"  {location} · title PNG {art.PixelWidth} × {art.PixelHeight}." :
                $"  {location} · no usable transparent logo, text heading.");
        }
    }

    private static void CheckReadingArea(MainWindow shell)
    {
        var hero = shell.Page.Spotlight ?? throw new TestFailure("Missing title area.");
        var plot = Descendants<TextBlock>(hero).First(t => t.Text.StartsWith("海面上浮现", StringComparison.Ordinal));
        var shade = Descendants<Border>(hero).Select(border => border.Background).OfType<LinearGradientBrush>()
            .Single(b => b.MappingMode == BrushMappingMode.Absolute && b.StartPoint.Y == b.EndPoint.Y);
        var edge = plot.TranslatePoint(new Point(plot.ActualWidth, 0), hero).X;
        // Both text and its shade are offset from the expanded column. Measure
        // the rendered edge of the gradient in the same coordinates as the plot.
        var stop = shade.GradientStops.Last(s => s.Color.A >= 170);
        double shadedThrough = shade.Transform.Transform(new Point(shade.EndPoint.X * stop.Offset, 0)).X;
        if (shadedThrough < edge - 1.5 || shadedThrough > hero.ActualWidth * .84)
            throw new TestFailure($"Title shade did not fit the copy ({edge:F1}/{shadedThrough:F1}/{hero.ActualWidth:F1}).");
    }

    private static async Task CheckEpisodeStillsAsync(HorizontalShelf shelf, FixtureStills stills)
    {
        static int Sample(BitmapSource bitmap)
        {
            var rgb = new FormatConvertedBitmap(bitmap, PixelFormats.Bgr32, null, 0);
            var pixel = new byte[4];
            rgb.CopyPixels(new Int32Rect(rgb.PixelWidth / 2, rgb.PixelHeight / 2, 1, 1), pixel, 4, 0);
            return BitConverter.ToInt32(pixel) & 0xFFFFFF;
        }
        var cards = EpisodeShelfTests.CompactCards(shelf);
        var palette = new HashSet<int>();
        foreach (var card in cards)
        {
            var number = AutomationProperties.GetPositionInSet(card);
            var image = Descendants<Image>(card).Single();
            await Until(() => image.Source is BitmapSource);
            using var input = new MemoryStream(stills.Episode(number), writable: false);
            var expected = BitmapFrame.Create(input, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            int actual = Sample((BitmapSource)image.Source);
            if (Sample(expected) != actual || !palette.Add(actual))
                throw new TestFailure($"Episode {number} image {image.Source.Width}×{image.Source.Height} {actual:X6} vs {expected.Width}×{expected.Height} {Sample(expected):X6}.");
        }
        if (palette.Count < 3) throw new TestFailure("Expected at least three distinct episode stills.");
    }

    private static void HoverPoster(Button poster, RoutedEvent evt) =>
        poster.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = evt });

    private static async Task CheckHomePosterTitlesAsync(MainWindow shell, LibraryHandler handler, BitmapSource movie)
    {
        var film = FindButtons(shell.Page, "潮汐以外").Single();
        CheckMovieCard(film);
        var preview = Descendants<TitleArt>(film).Single();
        HoverPoster(film, Mouse.MouseEnterEvent);
        HoverPoster(film, Mouse.MouseLeaveEvent);

        var resume = Descendants<HorizontalShelf>(shell.Page).First();
        var episode = FindButtons(resume, "星环观测站").First();
        HoverPoster(episode, Mouse.MouseEnterEvent);
        await Task.Delay(250);
        if (preview.Settled) throw new TestFailure("A quick pass over a movie loaded its preview.");
        // Hover and keyboard focus share the same overlay, even when the logo is cached.
        if (FindButtons(shell.Page, "星环观测站").Any(button => Descendants<TitleArt>(button).Any()) ||
            handler.LogoRequests != 1)
            throw new TestFailure("A series or episode on the home page created or requested title art.");
        SmoothScrollTests.CheckPlaySurface(Descendants<Button>(episode).Single());
        HoverPoster(episode, Mouse.MouseLeaveEvent);

        HoverPoster(film, Mouse.MouseEnterEvent);
        await Until(() => preview.Settled);
        if (!preview.IsVisible || preview.Graphic != movie || handler.MovieLogoRequests != 1)
            throw new TestFailure("Movie poster hover did not reuse its title PNG.");
        HoverPoster(film, Mouse.MouseLeaveEvent);
    }

    private static async Task LogosAsync()
    {
        await CheckMovieRoutingAsync();
        CheckLogoPixels();
        var root = Directory.CreateTempSubdirectory("LovisPlayer-logo-");
        try
        {
            await CheckLogoCacheAsync(Path.Combine(root.FullName, "title-cache"));
            var handler = new LibraryHandler();
            handler.UseTitleArt();
            var delayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            handler.BeforeReply = (path, ct) => path.Contains("/Movie-1/Images/Logo/", StringComparison.Ordinal)
                ? delayed.Task.WaitAsync(ct) : Task.CompletedTask;
            using var services = new PlayerServices(root.FullName, new HttpClient(handler));
            var profile = LibraryHandler.CreateSource();
            services.Settings.Sources.Add(profile);
            services.Select(profile);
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
                if (SystemParameters.HighContrast)
                {
                    if (Heading(shell) != null || handler.LogoRequests != 0) throw new TestFailure("High contrast logo.");
                    Console.WriteLine("PASS  High contrast uses text headings.");
                    return;
                }
                await Until(() => handler.MovieLogoRequests == 1);
                var mark = Heading(shell) ?? throw new TestFailure("Missing title overlay.");
                var label = Descendants<TextBlock>(mark).Single();
                var details = FindButtons(shell, "查看详情").Single();
                var before = details.TranslatePoint(default, shell);
                if (label.Text != "潮汐以外" || label.Opacity != 1 || mark.Graphic != null ||
                    handler.SeriesLogoRequests != 0)
                    throw new TestFailure("A pending logo hid its title or the gallery eagerly fetched logos.");
                delayed.SetResult();
                await Until(() => mark.Settled);
                await Task.Delay(300);
                await Idle(shell);
                var movie = mark.Graphic;
                if (movie is not { IsFrozen: true } || movie.PixelWidth > TitleArt.PixelWidth ||
                    label.Opacity > .01 || (details.TranslatePoint(default, shell) - before).Length > .55)
                    throw new TestFailure("A late title image was missing or moved the play actions.");

                // Override the local resource, leaving the user's system theme alone.
                shell.Resources[SystemParameters.HighContrastKey] = true;
                await Idle(shell);
                if (label.Opacity != 1 || Descendants<Image>(mark).Single().IsVisible)
                    throw new TestFailure("High contrast did not restore the text heading on an open page.");
                shell.Resources.Remove(SystemParameters.HighContrastKey);
                await Idle(shell);
                if (label.Opacity > .01 || !Descendants<Image>(mark).Single().IsVisible ||
                    handler.MovieLogoRequests != 1 || (details.TranslatePoint(default, shell) - before).Length > .55)
                    throw new TestFailure("Restoring title art reloaded the image or moved a button.");
                await InvokeAsync(shell, details);
                if (Heading(shell)?.Graphic != movie || handler.MovieLogoRequests != 1)
                    throw new TestFailure("Movie details did not immediately reuse the cached PNG.");
                await InvokeAsync(shell, shell.BackButton);
                await ClickAsync(shell, "下一个推荐");
                await Until(() => shell.Page.FeaturedId == "Movie-2");
                await Task.Delay(620);
                if (Heading(shell) != null || !Text(shell.Page.Spotlight!, "星海航行日志") || handler.LogoRequests != 1)
                    throw new TestFailure("A text-only slide inherited the previous logo.");

                void LongHeading()
                {
                    var longTitle = Descendants<TextBlock>(shell.Page.Spotlight!)
                        .First(t => t.Text.StartsWith("星海航行日志", StringComparison.Ordinal));
                    if (longTitle.ActualHeight < 1.9 * longTitle.LineHeight || longTitle.ActualHeight > 2.1 * longTitle.LineHeight)
                        throw new TestFailure("The fallback heading did not have room for two lines.");
                }
                LongHeading();
                CheckReadingArea(shell);
                await CaptureAsync(shell, "long-heading");
                await ClickAsync(shell, "查看详情");
                LongHeading();
                await InvokeAsync(shell, shell.BackButton);
                await CheckHomePosterTitlesAsync(shell, handler, movie);
                if (_captures != null)
                {
                    await ClickAsync(shell, "电影");
                    var film = FindButtons(shell.Page, "潮汐以外").Single();
                    CheckMovieCard(film);
                    HoverPoster(film, Mouse.MouseEnterEvent);
                    await Until(() => Descendants<TitleArt>(film).Single().Settled);
                    await CaptureAsync(shell, "movie-hover");
                    HoverPoster(film, Mouse.MouseLeaveEvent);
                    await InvokeAsync(shell, shell.BackButton);
                }
                var all = FindButtons(shell.Page, "查看全部").ToList();
                await InvokeAsync(shell, all[^1]);
                var series = FindButtons(shell.Page, "星环观测站").First();
                HoverPoster(series, Mouse.MouseEnterEvent);
                await Task.Delay(250);
                if (Descendants<TitleArt>(series).Any() || handler.LogoRequests != 1 ||
                    Descendants<TextBlock>(series).Any(text => text.Text == Glyph.Info))
                    throw new TestFailure("Series poster hover added a logo, a logo request or a details glyph.");
                await CaptureAsync(shell, "hover-logo");
                HoverPoster(series, Mouse.MouseLeaveEvent);
                await InvokeAsync(shell, series);
                var heading = Heading(shell) ?? throw new TestFailure("Missing series title.");
                await Until(() => heading.Settled);
                var graphic = heading.Graphic;
                if (graphic == null || graphic == movie || handler.SeriesLogoRequests != 1)
                    throw new TestFailure("Series details did not load their own title PNG on first use.");
                var row = Descendants<HorizontalShelf>(shell.Page).First();
                await CheckEpisodeStillsAsync(row, handler.Stills!);
                var card = EpisodeShelfTests.CompactCards(row).First();
                HoverPoster(card, Mouse.MouseEnterEvent);
                if (Descendants<TitleArt>(card).Any()) throw new TestFailure("Episode hover added title art.");
                SmoothScrollTests.CheckPlaySurface(Descendants<Button>(card).Single());
                await CaptureAsync(shell, "episode-play");
                HoverPoster(card, Mouse.MouseLeaveEvent);
                card.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(card),
                    Environment.TickCount, Key.Apps)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                await Idle(shell);
                CheckReadingArea(shell);
                await CaptureAsync(shell, "episode");
                shell.Width = 852;
                await Idle(shell);
                CheckReadingArea(shell);
                await CheckEpisodeStillsAsync(Descendants<HorizontalShelf>(shell.Page).First(), handler.Stills!);
                await CaptureAsync(shell, "episode-compact");
                shell.Width = 1290;
                await Idle(shell);
                if (!Text(shell.Page, "涨潮之前") || Heading(shell)?.Graphic != graphic ||
                    handler.SeriesLogoRequests != 1 || handler.PngLogoRequests != 2 || handler.LogoRequests != 2)
                    throw new TestFailure("Episode title or parent PNG reuse failed.");
                services.Settings.ShowTitleArt = false;
                await ClickAsync(shell, "刷新");
                if (Heading(shell) != null || !Text(shell.Page.Spotlight!, "星环观测站"))
                    throw new TestFailure("Text-only preference was ignored.");
                Console.WriteLine("PASS  Title art, text fallback, movie preview, clean series and episode cards, parent inheritance, distinct episode frames, two logo requests.");
            }
            finally { delayed.TrySetResult(); shell.Close(); }
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task CheckLogoCacheAsync(string folder)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(16, 8, 96, 96, PixelFormats.Bgra32,
            null, new byte[16 * 8 * 4], 16 * 4)));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        byte[] empty = stream.ToArray(), good = new FixtureLogos().Movie;
        int requests = 0;
        var art = new Artwork("mock/Logo/title", TitleArt.PixelWidth,
            _ => Task.FromResult(Interlocked.Increment(ref requests) == 1 ? empty : good), IsLogo: true);

        using (var cache = new ArtCache(folder))
        {
            if (await cache.GetAsync(art, default) != null || Directory.EnumerateFiles(folder, "*.art").Any())
                throw new TestFailure("An empty placeholder entered the title cache.");
            if (await cache.GetAsync(art, default) is not CroppedBitmap { Source: { } original } logo ||
                ArtCache.PixelBytes(logo) != (long)original.PixelWidth * original.PixelHeight * 4 || requests != 2)
                throw new TestFailure("A recovered title did not account for its backing bitmap.");
        }
        using (var reopened = new ArtCache(folder))
            if (await reopened.GetAsync(art, default) is not CroppedBitmap || requests != 2)
                throw new TestFailure("A valid title did not survive a cache restart.");

        // Simulate a previous build caching an empty 200 response from a proxy.
        await File.WriteAllBytesAsync(Directory.EnumerateFiles(folder, "*.art").Single(), empty);
        using var upgraded = new ArtCache(folder);
        if (await upgraded.GetAsync(art, default) is not CroppedBitmap || requests != 3)
            throw new TestFailure("A cached placeholder prevented recovery from the server.");
    }

    private static void CheckLogoPixels()
    {
        var pixels = new byte[90 * 20 * 4];
        BitmapSource Png() => BitmapSource.Create(90, 20, 96, 96, PixelFormats.Bgra32, null, pixels, 90 * 4);
        void Reject()
        {
            try { LogoImage.Prepare(Png()); }
            catch (InvalidDataException) { return; }
            throw new TestFailure("A placeholder replaced the text heading.");
        }
        Reject();
        for (int x = 5; x < 85; x++)
            for (int y = 6; y < 14; y++) pixels[(y * 90 + x) * 4 + 3] = 255;
        var dark = LogoImage.Prepare(Png());
        if (dark.PixelWidth != 84 || dark.PixelHeight != 12 || !dark.IsFrozen || !LogoImage.NeedsLight(dark))
            throw new TestFailure("Incorrect logo padding or contrast.");
        Array.Fill(pixels, (byte)255);
        Reject();
    }
}
