using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using LovisPlayer.Core;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Playback;

namespace LovisPlayer.UiTests;

internal static partial class DanmuMotionTests
{
    private readonly record struct BurstSample(TimeSpan RenderingTime, long Stamp, double SampleAge, int Count, int Added);

    // Deliberately isolates the transparent overlay from the decoder. Several lanes
    // enter at the same instant. The fake decoder changes its report only at 24 Hz.
    internal static async Task RunBurstsAsync()
    {
        var layer = new DanmakuLayer();
        var window = new Window
        {
            Width = 1440,
            Height = 810,
            Left = -24000,
            Top = -24000,
            WindowStyle = WindowStyle.None,
            WindowStartupLocation = WindowStartupLocation.Manual,
            AllowsTransparency = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            Background = Brushes.Transparent,
            Content = layer
        };
        var parent = new Window
        {
            Width = 1440,
            Height = 810,
            Left = -24000,
            Top = -24000,
            WindowStyle = WindowStyle.None,
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowInTaskbar = false,
            ShowActivated = false,
            Background = Brushes.Black
        };
        parent.Show();
        window.Owner = parent;
        window.Show();
        try
        {
            await Task.Delay(200);
            layer.CompositionWindow = new System.Windows.Interop.WindowInteropHelper(parent).Handle;
            layer.ApplyOptions(new() { Size = 16, Area = .85, Duration = 3.4, MaxRows = 24 });
            var badge = new Rect(24, 68, 72, 22);
            layer.SetExclusions(Rect.Empty, badge, 6);
            var comments = Enumerable.Range(0, 24 * 32).Select(i =>
                new DanmakuComment((i / 24) * .48, $"第{i:D3}次观测 · 航向北极星 {i % 3} ★",
                    (uint)(0x87AF89 + i * 37))).ToArray();
            var reports = Enumerable.Range(0, 24 * 17).Select(i => new PlaybackSnapshot
            {
                Loaded = true,
                Started = true,
                Position = i / 24d,
                Speed = 1
            }).ToArray();
            layer.Sync(0, true);
            long start = Stopwatch.GetTimestamp();
            layer.SetComments(comments);
            Console.WriteLine($"  Cold first batch · {layer.DisplayedCount} visible · " +
                $"UI {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F2} ms.");
            await Task.Delay(550);
            start = Stopwatch.GetTimestamp();
            long entered = 0;
            layer.ReadSnapshot = () =>
            {
                entered = Stopwatch.GetTimestamp();
                int i = (int)(Stopwatch.GetElapsedTime(start, entered).TotalSeconds * 24);
                return reports[Math.Clamp(i, 0, reports.Length - 1)];
            };
            layer.Sync(0, false);
            var samples = new List<BurstSample>(1900);
            int duplicates = 0;
            long previous = layer.Entries;
            void Capture(object? sender, EventArgs args)
            {
                // DirectComposition arrivals can run between WPF frames. This is the
                // most recent media sample's age at observation, not UI work time.
                long now = Stopwatch.GetTimestamp();
                var time = ((RenderingEventArgs)args).RenderingTime;
                if (samples.Count != 0 && time == samples[^1].RenderingTime) { duplicates++; return; }
                int count = layer.DisplayedCount, added = checked((int)(layer.Entries - previous));
                previous = layer.Entries;
                double sampleAge = entered > 0 ? Stopwatch.GetElapsedTime(entered, now).TotalMilliseconds : 0;
                samples.Add(new(time, now, sampleAge, count, added));
            }

            long allocations = GC.GetAllocatedBytesForCurrentThread();
            CompositionTarget.Rendering += Capture;
            try { await Task.Delay(7150); }
            finally { CompositionTarget.Rendering -= Capture; }
            double seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - allocations;
            Check(samples.Count > 90 && samples.Max(s => s.Count) is >= 42 and <= DanmakuScheduler.MaxVisible,
                "The dense animation did not reach a representative load.");
            var intervals = samples.Zip(samples.Skip(1), (a, b) => Stopwatch.GetElapsedTime(a.Stamp, b.Stamp).TotalMilliseconds).ToArray();
            var wpf = samples.Zip(samples.Skip(1), (a, b) => (b.RenderingTime - a.RenderingTime).TotalMilliseconds).ToArray();
            var arrival = samples.Skip(1).Where(s => s.Added > 0).ToArray();
            Check(arrival.Length >= 4, "Not enough simultaneous entry batches.");
            Console.WriteLine($"  Renderer · {(layer.Independent ? "DirectComposition" : "WPF")} · " +
                $"pre-warmed arrivals {layer.PreparedEntries} · DPI {VisualTreeHelper.GetDpi(layer).DpiScaleX:P0}.");
            Console.WriteLine($"  Bursts · {samples.Count / seconds:F1} WPF callbacks/s · duplicate {duplicates} · " +
                $"visible max {samples.Max(f => f.Count)} · added {arrival.Sum(f => f.Added)} over {arrival.Length} updates · " +
                $"UI allocation {bytes / 1024 / seconds:F0} KiB/s.");
            Console.WriteLine($"  Wall p95/max {P95(intervals):F2}/{intervals.Max():F2} ms · >20ms {intervals.Count(t => t > 20)}/{intervals.Length} · " +
                $"WPF p95/max {P95(wpf):F2}/{wpf.Max():F2} ms · sample age at entry p95/max {P95(arrival.Select(s => s.SampleAge)):F2}/{arrival.Max(s => s.SampleAge):F2} ms.");

            bool native = layer.Independent;
            if (native) Check(layer.PreparedEntries > 0, "No prefetched glyphs were reused.");
            layer.ReadSnapshot = null;
            var seeks = new List<double>();
            foreach (var target in new[] { 1.4, 8.7, 2.6, 11.3, 1.4, 8.7, 2.6, 11.3 })
            {
                long before = Stopwatch.GetTimestamp();
                layer.Sync(target, true);
                seeks.Add(Stopwatch.GetElapsedTime(before).TotalMilliseconds);
                await Task.Delay(80);
            }
            Console.WriteLine($"  Paused seek · UI p95/max {P95(seeks):F2}/{seeks.Max():F2} ms.");
            Check(!layer.Independent && layer.DisplayedCount == VisualTreeHelper.GetChildrenCount(layer),
                "Pausing left an independent animation running.");
            var drawer = new Rect(920, 44, 440, 630);
            layer.SetExclusions(drawer, badge, 6);
            Check(layer.Clip is { } clip && !clip.FillContains(new Point(27, 78)) &&
                  !clip.FillContains(new Point(921, 46)) && clip.FillContains(new Point(600, 545)),
                "The independent HUD exclusions overlap or cover the wrong area.");
            layer.Sync(11.3, false);
            Check(!native || layer.Independent, "The native plane did not resume after a long pause.");
            layer.SetExclusions(Rect.Empty, badge, 6);
            Check(layer.Clip!.FillContains(new Point(921, 46)), "Closing the drawer retained its cutout.");
            layer.SetExclusions(Rect.Empty, Rect.Empty, 0);
            Check(layer.Clip == null, "Removing the HUD left a clip.");
            // Verify the real fallback with the same content and no output target.
            int visible = layer.DisplayedCount;
            layer.CompositionWindow = 0;
            Check(!layer.Independent && layer.DisplayedCount == visible &&
                  VisualTreeHelper.GetChildrenCount(layer) == visible, "Fallback lost the current lanes.");
            double beforeFallback = VisualTreeHelper.GetOffset((Visual)VisualTreeHelper.GetChild(layer, 0)).X;
            await Task.Delay(190);
            Check(VisualTreeHelper.GetOffset((Visual)VisualTreeHelper.GetChild(layer, 0)).X < beforeFallback,
                "The transparent fallback did not continue animating.");
            layer.Clear();
            Check(layer.DisplayedCount == 0, "Burst clear retained visible comments.");
            Console.WriteLine("PASS  Dense simultaneous entries, turnover, paused seeks and release.");
        }
        finally { window.Close(); parent.Close(); }
    }
}
