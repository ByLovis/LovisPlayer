using System.Diagnostics;
using System.Windows;
using LovisPlayer.Desktop.Services;
using LovisPlayer.Playback;

namespace LovisPlayer.UiTests;

internal static class DisplayWatcherTests
{
    internal static async Task RunAsync()
    {
        var host = new Window
        {
            Left = -20000,
            Top = -20000,
            Width = 350,
            Height = 200,
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        int calls = 0;
        using var allowOld = new ManualResetEventSlim();
        using var finished = new ManualResetEventSlim();
        var tracker = new DisplayWatcher(host, window =>
        {
            if (window == 0 || host.Dispatcher.CheckAccess()) throw new InvalidOperationException();
            int n = Interlocked.Increment(ref calls);
            if (n == 1)
            {
                allowOld.Wait(TimeSpan.FromSeconds(8));
                finished.Set();
            }
            return new DisplayInfo { Detected = true, HdrEnabled = n > 1, Name = $"screen-{n}" };
        });
        var values = new List<DisplayInfo>();
        try
        {
            host.Show();
            await Task.Delay(80);
            tracker.Bind(values.Add);
            await UntilAsync(() => Volatile.Read(ref calls) == 1);
            tracker.Bind(values.Add);
            await UntilAsync(() => values.Count == 1);
            allowOld.Set();
            await UntilAsync(() => finished.IsSet);
            await Task.Delay(50);
            if (values.Count != 1 || values[0] is not { HdrEnabled: true, Name: "screen-2" })
                throw new InvalidOperationException("An old display probe replaced current monitor information.");
            for (int i = 0; i < 8; i++) host.Left += 5;
            await UntilAsync(() => values.Count >= 2);
            if (values.Count != 2 || values[^1].Name != "screen-3" || calls != 3)
                throw new InvalidOperationException("A burst of movement was not coalesced.");
            host.Left += 34;
            tracker.Clear();
            await Task.Delay(420);
            if (calls != 3) throw new InvalidOperationException("A previous page kept querying the monitor.");
            Console.WriteLine("PASS  Background monitor read, stale display changes, move coalescing and navigation cleanup.");
        }
        finally { allowOld.Set(); host.Close(); }
    }

    private static async Task UntilAsync(Func<bool> ready)
    {
        var timer = Stopwatch.StartNew();
        while (!ready())
        {
            if (timer.Elapsed.TotalSeconds > 4) throw new TimeoutException("Display watcher did not refresh.");
            await Task.Delay(20);
        }
    }
}
