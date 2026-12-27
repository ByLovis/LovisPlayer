using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using LovisPlayer.Desktop;

namespace LovisPlayer.UiTests;

internal static partial class Program
{
    // Sample the actual shared WPF animation clock at 60 Hz. The capture must not
    // alter OS motion settings or synthesize a bounce on machines with motion off.
    private static async Task CaptureLibrarySelectionAsync(MainWindow shell)
    {
        if (!SystemParameters.ClientAreaAnimation || SystemParameters.HighContrast) return;
        Button ButtonFor(string label) => FindButtons(shell.Libraries, label).Single();
        var movie = ButtonFor("电影");
        var shows = ButtonFor("剧集");
        await InvokeAsync(shell, movie);
        await Until(() => shell.SelectionMotion == null && Posters(shell) >= 1);
        async Task RecordAsync(Button button, string name)
        {
            await CaptureAsync(shell, $"rail-{name}-00", 210);
            Fire(button);
            var clock = shell.SelectionMotion ?? throw new TestFailure("Missing library selection animation.");
            var controller = clock.Controller!;
            controller.Pause();
            await Until(() => clock.IsPaused && clock.CurrentTime.HasValue);
            var duration = clock.NaturalDuration.TimeSpan;
            int frames = (int)Math.Round(duration.TotalSeconds * 60);
            for (int i = 1; i < frames; i++)
            {
                controller.SeekAlignedToLastTick(duration * (i / (double)frames), TimeSeekOrigin.BeginTime);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                await CaptureAsync(shell, $"rail-{name}-{i:D2}", 0);
            }
            controller.Resume();
            await Until(() => shell.SelectionMotion == null);
            await Idle(shell);
            await CaptureAsync(shell, $"rail-{name}-end", 0);
        }
        await RecordAsync(shows, "shows");
        await RecordAsync(movie, "movie");
    }
}
