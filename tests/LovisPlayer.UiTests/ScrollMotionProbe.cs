using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

/// <summary>Compare scrolling on the same device using real WPF composition timestamps.
/// Activated only by --measure-scroll. The reported movement is not a panel scanout test.</summary>
internal static class ScrollMotionProbe
{
    internal static async Task RunAsync()
    {
        var folder = Directory.CreateTempSubdirectory("LovisPlayer-motion-");
        var window = new Window
        {
            Left = -21_000,
            Top = -21_000,
            Width = 944,
            Height = 560,
            WindowStartupLocation = WindowStartupLocation.Manual,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        try
        {
            using var cache = new ArtCache(folder.FullName);
            var stills = new FixtureStills();
            var art = Enumerable.Range(1, 8).Select(index => new Artwork($"motion-{index}", 360,
                _ => Task.FromResult(stills.Episode(index)))).ToArray();
            await Task.WhenAll(art.Select(a => cache.GetAsync(a, CancellationToken.None)));
            Button PosterAt(int index) => Poster.Create(new Tile($"试验样片 {index}", "2026 · 剧情",
                art[index % art.Length], () => { }, Badge: "4K HDR", Score: "8.2"), cache, CancellationToken.None);
            int created = 0;
            var shelf = new HorizontalShelf(1000, index =>
            {
                created++;
                return PosterAt(index);
            }, 164);
            var tiles = new TilePanel(164);
            for (int index = 0; index < 120; index++) tiles.Children.Add(PosterAt(index));
            var wall = new StackPanel { Children = { shelf, tiles, new Border { Height = 24_000 } } };
            var page = new SmoothScrollViewer
            {
                Content = wall,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Template = (ControlTemplate)Application.Current.FindResource("PageViewport")
            };
            window.Content = page;
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var row = (ScrollViewer)shelf.Children[0];
            var strip = (Panel)row.Content;
            double step = SmoothScrollViewer.WheelStep(SystemParameters.WheelScrollLines, page.ViewportHeight);
            double stride = (row.ExtentWidth + 16) / 1000;
            Console.WriteLine($"  Scale {VisualTreeHelper.GetDpi(page).DpiScaleX:F2} · step {step:F1}, stride {stride:F3} DIP, " +
                $"{tiles.Children.Count} posters, {art.Length} warm images.");
            if (!SystemParameters.ClientAreaAnimation || step <= 0)
                throw new InvalidOperationException("This comparison requires Windows animations and wheel scrolling.");
            await MeasureAsync("Page", step, () => page.RaiseEvent(new MouseWheelEventArgs(
                Mouse.PrimaryDevice, Environment.TickCount, -120)
            { RoutedEvent = Mouse.MouseWheelEvent }),
                () => -wall.TranslatePoint(default, page).Y, () => page.VerticalOffset);
            page.ScrollToHome();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            await MeasureAsync("Shelf", stride, () => shelf.WheelBy(120),
                () => -strip.TranslatePoint(default, row).X, () => row.HorizontalOffset);

            // Jitter near a virtualization seam should not continually recreate the same tile.
            shelf.Center(302);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            shelf.WheelBy(-2);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            int start = created, peak = strip.Children.Count;
            for (int i = 0; i < 40; i++)
            {
                shelf.WheelBy(i % 2 == 0 ? 4 : -4);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                peak = Math.Max(peak, strip.Children.Count);
            }
            Console.WriteLine($"  Shelf overscan · 40 seam crossings, {created - start} new cards, peak {peak}/1,000.");
        }
        finally
        {
            window.Close();
            folder.Delete(recursive: true);
        }
    }

    private static async Task MeasureAsync(string name, double step, Action wheel, Func<double> visual, Func<double> logical)
    {
        const int ticks = 32;
        const double period = .060;
        var frames = new List<(double Time, double Position)>(512);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TimeSpan? start = null, last = null;
        int sent = 0;
        void Rendering(object? sender, EventArgs e)
        {
            var stamp = ((RenderingEventArgs)e).RenderingTime;
            if (stamp == last) return;
            start ??= stamp;
            double time = (stamp - start.Value).TotalSeconds;
            // This handler subscribes first. Layout now reflects the movement
            // submitted by the preceding rendering callback, including its dt.
            if (last is { } previous) frames.Add(((previous - start.Value).TotalSeconds, visual()));
            last = stamp;
            while (sent < ticks && time >= sent * period)
            {
                wheel();
                sent++;
            }
            if (time >= ticks * period + .5) done.TrySetResult();
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread();
        CompositionTarget.Rendering += Rendering;
        try { await done.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { CompositionTarget.Rendering -= Rendering; }
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        var speeds = new List<double>();
        var intervals = new List<double>();
        for (int i = 1; i < frames.Count; i++)
        {
            var (time, position) = frames[i];
            if (time < .32 || time > (ticks - 1) * period) continue;
            double dt = time - frames[i - 1].Time;
            intervals.Add(dt * 1000);
            speeds.Add((position - frames[i - 1].Position) / dt);
        }
        if (speeds.Count < 3) throw new InvalidOperationException($"Not enough frames for {name}.");
        double error = Math.Abs(logical() - ticks * step);
        double variation = P95(speeds.Select(speed => Math.Abs(speed * period / step - 1)));
        Console.WriteLine($"  {name} · {ticks} detents at {period * 1000:F0} ms, {speeds.Count} samples, " +
            $"speed deviation P95 {variation:P2}, stopped/reversed {speeds.Count(x => x <= 0)}, " +
            $"frame P95 {P95(intervals):F2} ms, UI allocation {allocated / 1024:N0} KiB, target error {error:F3} DIP.");
        if (error > 1) throw new InvalidOperationException($"{name} lost input.");
    }

    private static double P95(IEnumerable<double> samples)
    {
        var values = samples.Order().ToArray();
        return values[(int)Math.Ceiling(.95 * values.Length) - 1];
    }
}
