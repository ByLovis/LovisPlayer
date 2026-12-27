using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Controls;

namespace LovisPlayer.UiTests;

internal static partial class Program
{
    // No screenshot reads on the measured path. These are WPF composition
    // callbacks from the offline window, not physical display refreshes.
    private static async Task MeasureSidebarAsync(MainWindow shell)
    {
        if (!SystemParameters.ClientAreaAnimation || SystemParameters.HighContrast) return;
        var times = new List<double>(400);
        int changes = 0, reflows = 0;
        double error = 0;
        void Reflow(object sender, SizeChangedEventArgs e) => reflows++;
        shell.Page.SizeChanged += Reflow;
        try
        {
            for (int turn = 0; turn < 8; turn++)
            {
                bool closing = turn % 2 == 0;
                TimeSpan? last = null;
                double previous = shell.RailSlide.X;
                void Render(object? sender, EventArgs e)
                {
                    if (e is not RenderingEventArgs frame || frame.RenderingTime == last) return;
                    double x = shell.RailSlide.X;
                    if (Math.Abs(x - previous) < .001) return;
                    if (closing ? x > previous : x < previous)
                        throw new TestFailure("Unexpected direction change while moving the sidebar.");
                    if (last != null) times.Add((frame.RenderingTime - last.Value).TotalMilliseconds);
                    last = frame.RenderingTime;
                    previous = x;
                    var expected = x + shell.ExpandedInset + shell.PageGutter;
                    error = Math.Max(error, Math.Abs(shell.Page.TranslatePoint(default, shell).X - expected));
                    changes++;
                }
                shell.PageLight.Track(shell.CollapseSidebar.TranslatePoint(
                    new Point(shell.CollapseSidebar.ActualWidth / 2, shell.CollapseSidebar.ActualHeight / 2), shell.PageLight));
                CompositionTarget.Rendering += Render;
                try
                {
                    Fire(shell.CollapseSidebar);
                    await Until(() => shell.SidebarMotion == null);
                    await Idle(shell);
                }
                finally { CompositionTarget.Rendering -= Render; }
            }
        }
        finally
        {
            shell.Page.SizeChanged -= Reflow;
            shell.PageLight.Extinguish(true);
        }
        if (times.Count == 0 || error > 1.25 || reflows > 8)
            throw new TestFailure($"Sidebar frames {changes}, layout changes {reflows}, drift {error:F2} DIP.");
        times.Sort();
        Console.WriteLine($"  Sidebar · 8 toggles · {changes} changes · {reflows} page resizes · drift {error:F2} DIP · " +
            $"WPF interval median/p95/max {times[times.Count / 2]:F2}/{times[(int)(times.Count * .95)]:F2}/{times[^1]:F2} ms.");
    }

    private static async Task MeasureLibraryMotionAsync(MainWindow shell)
    {
        var view = shell.Scroller;
        if (!SystemParameters.ClientAreaAnimation || SystemParameters.WheelScrollLines == 0)
        {
            Console.WriteLine("SKIP  System setting disables animations or wheel scrolling.");
            return;
        }
        // Use an offline, decoded cover. Both runs keep the same viewport and
        // receive the same wheel packets. No global input or display changes.
        await Task.Delay(800);
        using var process = Process.GetCurrentProcess();
        foreach (var mode in new[] { GlassAppearance.Automatic, GlassAppearance.Lightweight,
                     GlassAppearance.Lightweight, GlassAppearance.Automatic })
        {
            LiquidGlass.SetAppearance(shell, mode);
            view.StopMotion();
            view.ScrollToTop();
            await Idle(shell);
            await Task.Delay(400);
            var frames = new List<double>(900);
            var clock = Stopwatch.StartNew();
            double step = SmoothScrollViewer.WheelStep(SystemParameters.WheelScrollLines, view.ViewportHeight);
            int count = Math.Clamp((int)(Math.Min(410, view.ScrollableHeight) / step), 1, 6);
            if (view.ScrollableHeight < 1) throw new TestFailure("Motion probe has no scrollable content.");
            TimeSpan? previous = null;
            double offset = view.VerticalOffset, travel = 0;
            int changes = 0, samples = 0;
            void Frame(object? sender, EventArgs e)
            {
                if (e is not RenderingEventArgs f || f.RenderingTime == previous) return;
                if (previous is { } start) frames.Add((f.RenderingTime - start).TotalMilliseconds);
                previous = f.RenderingTime;
                if (Math.Abs(view.VerticalOffset - offset) > .005)
                {
                    changes++;
                    travel += Math.Abs(view.VerticalOffset - offset);
                    offset = view.VerticalOffset;
                }
                double t = clock.Elapsed.TotalSeconds;
                shell.PageLight.Track(new Point(425 + Math.Sin(t * 4) * 253, 125 + Math.Sin(t * 7) * 97));
                samples++;
            }
            var cpu = process.TotalProcessorTime;
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            clock.Restart();
            CompositionTarget.Rendering += Frame;
            try
            {
                for (int burst = 0; burst < 8; burst++)
                {
                    int delta = Mouse.MouseWheelDeltaForOneLine * (burst % 2 == 0 ? -1 : 1);
                    for (int i = 0; i < count; i++)
                    {
                        view.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta)
                        { RoutedEvent = Mouse.MouseWheelEvent });
                        await Task.Delay(66);
                    }
                    await Task.Delay(100);
                }
                await Until(() => !view.IsAnimating);
            }
            finally
            {
                CompositionTarget.Rendering -= Frame;
                shell.PageLight.Extinguish(true);
            }
            var elapsed = clock.Elapsed;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
            var used = process.TotalProcessorTime - cpu;
            if (changes == 0 || frames.Count < 3 || travel < 100) throw new TestFailure("Missing wheel output.");
            frames.Sort();
            double p95 = frames[(int)(frames.Count * .95)];
            double cores = used.TotalSeconds / elapsed.TotalSeconds;
            Console.WriteLine($"  {mode}, {shell.ActualWidth:F0} × {shell.ActualHeight:F0} DIP · " +
                $"{changes} position changes · {travel:F1} DIP · {samples / elapsed.TotalSeconds:F1} WPF fps · " +
                $"frame p95/max {p95:F2}/{frames[^1]:F2} ms · UI {allocated / 1024 / elapsed.TotalSeconds:F0} KiB/s · " +
                $"CPU {cores * 100 / Environment.ProcessorCount:F2}%.");
        }
        Console.WriteLine("PASS  Four animated, pointer-lit library scroll runs. No synthetic desktop input.");
    }
}
