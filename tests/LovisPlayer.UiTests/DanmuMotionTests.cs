using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

/// <summary>Compare a retained comment's position with the WPF frame timestamp and
/// the actual libmpv clock. No screen capture, video readback or system input.</summary>
internal static partial class DanmuMotionTests
{
    internal static async Task RunAsync()
    {
        var profile = Directory.CreateTempSubdirectory("LovisPlayer-danmu-motion-");
        try
        {
            using var app = new PlayerServices(profile.FullName, new HttpClient(new LibraryHandler()));
            app.Settings.Player = new PlaybackOptions { Mute = true, Volume = 0, Resume = false, Skip = SkipMode.Off };
            app.Settings.ReportProgress = app.Settings.KeepHistory = false;
            app.Settings.Danmaku = new DanmakuOptions { Enabled = true, AutoLoad = false, Duration = 16, Area = .8 };
            string sample = Path.Combine(AppContext.BaseDirectory, "Assets", "HDR10.mp4");
            var player = new PlayerWindow(app, [new("弹幕运动测试", sample) { IsTest = true }], 0)
            {
                Width = 1440,
                Height = 810,
                Left = -24000,
                Top = -24000,
                WindowStartupLocation = WindowStartupLocation.Manual,
                ShowInTaskbar = false,
                ShowActivated = false
            };
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.Closed += (_, _) => closed.TrySetResult();
            player.Show();
            try
            {
                var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
                var layer = ui.Danmaku;
                var seek = ui.Timeline;
                async Task Until(Func<bool> ready)
                {
                    var timer = Stopwatch.StartNew();
                    while (!ready())
                    {
                        if (closed.Task.IsCompleted || ui.ErrorButtons.IsVisible || timer.Elapsed.TotalSeconds > 10)
                            throw new TimeoutException("Timed out waiting for the comment motion fixture.");
                        await Task.Delay(20);
                    }
                }
                static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                double X(double seconds) => 6 + (seek.ActualWidth - 12) * seconds / seek.Maximum;
                bool At(double seconds) => !player.State.Seeking && Math.Abs(player.State.Position - seconds) < .09;
                double Left() => layer.CommittedLeft(0, Stopwatch.GetTimestamp());

                await Until(() => player.State.Started && seek.IsEnabled && seek.Value > .3);
                Click(ui.Toggle);
                await Until(() => player.State.Paused);
                // The first comment starts at the right edge at t=0 and survives the whole clip.
                // Calibrate with a paused seek so glyph metrics and DPI need no assumptions.
                layer.SetComments(Enumerable.Range(0, 192).Select(i =>
                    new DanmakuComment(i / 12d, $"观测记录 {i:D3} · 匀速滚动", i % 2 == 0 ? 0xFFFFFFu : 0x76E7C7u)).ToArray());
                seek.Value = 8;
                await Until(() => At(8) && layer.DisplayedCount > 10);
                await Task.Delay(280);
                double speed = (layer.ActualWidth - Left()) / player.State.Position;
                double Sample(long stamp) => (layer.ActualWidth - layer.CommittedLeft(0, stamp)) / speed;
                double MediaTime() => Sample(Stopwatch.GetTimestamp());
                Check(speed > 0 && double.IsFinite(speed), "No calibration movement.");
                seek.Value = 1;
                await Until(() => At(1) && Math.Abs(MediaTime() - 1) < .1);
                await Task.Delay(250);
                double paused = Left();
                await Task.Delay(280);
                Check(Math.Abs(Left() - paused) < .001, "Paused comments drifted.");
                var first = (Visual)VisualTreeHelper.GetChild(layer, 0);
                Check(!layer.SnapsToDevicePixels && !layer.UseLayoutRounding &&
                      VisualTreeHelper.GetCacheMode(first) is BitmapCache { SnapsToDevicePixels: false },
                    "The overlay is rounding moving glyphs to whole pixels.");
                double dpi = VisualTreeHelper.GetDpi(layer).DpiScaleX;
                layer.DelaySeconds = .25 / (speed * dpi);
                Check(Math.Abs((Left() - paused) * dpi - .25) < .01, "Lost a quarter-pixel comment offset.");
                layer.DelaySeconds = 0;

                Click(ui.Toggle);
                await Until(() => !player.State.Paused && player.State.Position > 1.6);
                var normal = await MeasureAsync(player, ui, 1, 3200, Sample);
                Click(ui.Rate);
                Click(ui.DrawerItems.Children.OfType<Button>().Single(b => AutomationProperties.GetName(b) == "2×"));
                await Until(() => player.State.Speed == 2);
                await Task.Delay(400);
                var fast = await MeasureAsync(player, ui, 2, 1900, Sample);

                seek.BeginGesture(X(5));
                await Until(() => player.State.Paused);
                await Task.Delay(250);
                paused = Left();
                seek.MoveTo(X(2));
                await Task.Delay(260);
                Check(Math.Abs(Left() - paused) < .001 && Math.Abs(MediaTime() - player.State.Position) < .12,
                    "A drag preview moved paused comments away from the video.");
                seek.EndGesture(X(2));
                Check(Math.Abs(MediaTime() - 2) < .1, "The committed seek did not move the comments immediately.");
                await Until(() => !player.State.Paused && player.State.Position is > 2.6 and < 4 &&
                                  Math.Abs(MediaTime() - player.State.Position) < .16);
                layer.Visibility = Visibility.Collapsed;
                await Task.Delay(500);
                Check(layer.DisplayedCount == 0, "Hidden comments retained visuals.");
                layer.Visibility = Visibility.Visible;
                await Until(() => layer.DisplayedCount > 0 &&
                                  Math.Abs(MediaTime() - player.State.Position) < .16);
                layer.Clear();
                Check(layer.DisplayedCount == 0, "Clearing comments retained visuals.");
                CheckStalledClock();
                Check(normal && fast, "Excessive frame-to-frame speed error, reversals or media drift.");
                Console.WriteLine("PASS  Subpixel motion, pause, rate change, drag preview, seek, restore, clear and stalled clock.");
            }
            finally
            {
                if (!closed.Task.IsCompleted) player.Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(12));
            }
        }
        finally { profile.Delete(recursive: true); }
    }

    private readonly record struct Frame(TimeSpan Time, double Position, double Media, long WallStamp, bool Independent);

    // A deterministic supplement to actual video playback. No real-time wait or
    // network failure is required to suspend a source and restart the WPF clock.
    private static void CheckStalledClock()
    {
        long scale = Stopwatch.Frequency;
        var clock = new DanmakuClock();
        clock.Observe(1, false, .25, scale, false);
        var stamp = TimeSpan.FromMilliseconds(120);
        Check(clock.Advance(stamp, scale + scale / 10) && Math.Abs(clock.Position - 1.025) < .0001 &&
              !clock.Advance(stamp, scale + scale / 8), "Quarter-speed or repeated frame handling failed.");
        Check(clock.Advance(stamp + TimeSpan.FromSeconds(1), scale * 2) && clock.Paused && clock.Position == 1,
            "A detached source allowed indefinite extrapolation.");
        Check(clock.Observe(42, false, 4, scale * 3, false) && !clock.Paused &&
              clock.Advance(TimeSpan.Zero, scale * 3 + scale / 10) && Math.Abs(clock.Position - 42.4) < .0001,
            "A restored source retained the previous animation timestamp.");
        Check(clock.Observe(42.38, true, 4, scale * 3 + scale / 8, true) &&
              !clock.Advance(stamp, scale * 4) && clock.Position == 42.38, "A cache pause advanced the clock.");
        Check(clock.Observe(42.38, false, 1, scale * 7, true) && !clock.Paused &&
              clock.Advance(stamp, scale * 7 + scale / 100) && Math.Abs(clock.Position - 42.39) < .0001,
            "Resuming at the same media position waited for the next decoder sample.");
        Check(clock.Advance(stamp, scale * 8) && clock.Paused &&
              !clock.Observe(42.38, false, 1, scale * 9, true) && clock.Paused,
            "A duplicate presentation prevented timeout or resumed a stalled decoder.");
        foreach (int hz in new[] { 60, 120, 160 })
            foreach (int rate in new[] { 1, 2 }) CheckCadence(hz, rate);
    }

    // Synthetic time, distinct from the measured decoder and WPF callbacks above.
    // Exercise a short missed interval, a changed animation epoch and repeated
    // callbacks at each cadence. A 24 Hz source cannot supply a position per tick.
    private static void CheckCadence(int hz, int rate)
    {
        var clock = new DanmakuClock();
        var steps = new List<double>();
        long scale = Stopwatch.Frequency;
        clock.Observe(0, false, rate, scale, false);
        clock.Advance(TimeSpan.Zero, scale);
        double time = 0, peakError = 0;
        for (int i = 1; i <= hz * 9; i++)
        {
            time += i == hz * 2 || i == hz * 6 ? .05 : 1d / hz;
            long wall = scale + (long)Math.Round(time * scale);
            double media = Math.Floor(time * 24) / 24 * rate;
            var stamp = TimeSpan.FromSeconds(time + (i >= hz * 3 ? .13 : 0) - (i >= hz * 5 ? 2 : 0));
            double before = clock.Position;
            Check(!clock.Observe(media, false, rate, wall, true), "A regular source report caused a seek.");
            Check(clock.Advance(stamp, wall) && clock.Position > before, "Continuous motion reversed or repeated.");
            double current = clock.Position;
            Check(!clock.Advance(stamp, wall + 1) && clock.Position == current, "Duplicate callback moved a comment.");
            steps.Add((current - before) * 1000 / rate);
            peakError = Math.Max(peakError, Math.Abs(current - time * rate));
        }
        Console.WriteLine($"  Synthetic {hz} Hz · {rate}× · normalized step p95/max {P95(steps):F2}/{steps.Max():F2} ms · " +
            $"max clock error {peakError * 1000:F1} ms.");
        Check(P95(steps) <= 1041d / hz && steps.Max() < 29 && peakError < .12 &&
              Math.Abs(clock.Position - time * rate) < .040, "An isolated stall caused a jump or sustained drift.");
    }

    private static async Task<bool> MeasureAsync(PlayerWindow player, PlayerOverlay ui, double rate, int ms, Func<long, double> time)
    {
        var frames = new List<Frame>(1500);
        int duplicates = 0, changed = 0;
        void Capture(object? sender, EventArgs args)
        {
            long stamp = Stopwatch.GetTimestamp();
            var frame = new Frame(((RenderingEventArgs)args).RenderingTime, time(stamp), player.State.Position, stamp,
                ui.Danmaku.Independent);
            if (frames.Count > 0 && frames[^1].Time == frame.Time)
            {
                // Only the WPF path is driven by these callbacks. For an independent
                // animation a clock correction can legally occur between them. The
                // isolated window probe measures its real movement separately.
                if (!frame.Independent && !frames[^1].Independent)
                {
                    duplicates++;
                    if (Math.Abs(frame.Position - frames[^1].Position) > .00001) changed++;
                }
            }
            else frames.Add(frame);
        }

        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        var elapsed = Stopwatch.StartNew();
        CompositionTarget.Rendering += Capture;
        try { await Task.Delay(ms); }
        finally { CompositionTarget.Rendering -= Capture; }
        double wall = elapsed.Elapsed.TotalSeconds;
        long bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        double usage = (process.TotalProcessorTime - cpu).TotalSeconds / wall / Environment.ProcessorCount;
        Check(frames.Count >= 20, "Too few distinct WPF frame timestamps for a motion sample.");

        var errors = new List<double>();
        var intervals = new List<double>();
        var callbacks = new List<double>();
        var steps = new List<double>();
        int reversed = 0, stuck = 0;
        for (int i = 1; i < frames.Count; i++)
        {
            double dt = (frames[i].Time - frames[i - 1].Time).TotalSeconds;
            double delta = frames[i].Position - frames[i - 1].Position;
            if (delta < 0) reversed++;
            if (Math.Abs(delta) < .00001) stuck++;
            intervals.Add(dt * 1000);
            double elapsedWall = Stopwatch.GetElapsedTime(frames[i - 1].WallStamp, frames[i].WallStamp).TotalSeconds;
            callbacks.Add(elapsedWall * 1000);
            if (frames[i].Independent && frames[i - 1].Independent) dt = elapsedWall;
            steps.Add(delta * 1000 / rate);
            if (dt > 0) errors.Add(Math.Abs(delta / (dt * rate) - 1));
        }
        double error = P95(errors);
        double skew = P95(frames.Select(f => Math.Abs(f.Media - f.Position)));
        Console.WriteLine($"  {rate}× · {frames.Count / wall:F1} WPF callbacks/s · native samples {frames.Count(f => f.Independent)}/{frames.Count} · WPF p95/max {P95(intervals):F2}/{intervals.Max():F2} ms · " +
            $"callback wall p95/max {P95(callbacks):F2}/{callbacks.Max():F2} ms · submitted step p95/max {P95(steps):F2}/{steps.Max():F2} ms · " +
            $"speed error p95 {error:P2}, >10% {errors.Count(x => x > .1)}/{errors.Count} · media delta p95 {skew * 1000:F1} ms · " +
            $"reversed/stuck {reversed}/{stuck} · changed/duplicate fallback callbacks {changed}/{duplicates} · " +
            $"CPU {usage:P2} · UI alloc {bytes / 1024 / wall:F0} KiB/s · visible {ui.Danmaku.DisplayedCount}.");
        return error < .06 && skew < .16 && reversed == 0 && stuck == 0 && changed == 0;
    }

    private static double P95(IEnumerable<double> samples)
    {
        var sorted = samples.Order().ToArray();
        return sorted[(int)((sorted.Length - 1) * .95)];
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
