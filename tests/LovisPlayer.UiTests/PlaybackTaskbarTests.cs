using System.Windows;
using System.Windows.Media;
using System.Windows.Shell;
using LovisPlayer.Desktop;

namespace LovisPlayer.UiTests;

internal static class PlaybackTaskbarTests
{
    internal static void Run()
    {
        Check(Thread.CurrentThread.GetApartmentState() == ApartmentState.STA, "test requires an STA");
        int previous = 0, toggle = 0, next = 0;
        var controls = new PlaybackTaskbar(() => previous++, () => toggle++, () => next++);
        var info = controls.Info;
        var buttons = info.ThumbButtonInfos;
        Check(info.Description == "LovisPlayer" && buttons.Count == 3, "private shell caption and three buttons");
        Check(buttons.All(b => !b.IsEnabled), "initial actions disabled");
        Check(buttons[0].Description == "上一项" && buttons[2].Description == "下一项", "navigation captions");
        foreach (var button in buttons)
        {
            Check(button.ImageSource is DrawingImage { IsFrozen: true, Width: 24, Height: 24 }, "cached vector icons");
            Check(button.Visibility == Visibility.Visible && !button.DismissWhenClicked, "thumbnail stays open");
        }

        controls.Update(25, 100, false, false, false, false, true);
        Check(info.ProgressState == TaskbarItemProgressState.Normal && info.ProgressValue == .25, "normal progress");
        Check(!buttons[0].IsEnabled && buttons[1].IsEnabled && buttons[2].IsEnabled, "first item controls");
        var pause = buttons[1];
        Check(pause.Description == "暂停", "pause caption");
        foreach (var button in buttons) button.Command?.Execute(null);
        Check(previous == 0 && toggle == 1 && next == 1, "enabled actions only");

        // The player timer runs more often than the shell should receive progress notifications.
        int changes = 0;
        info.Changed += (_, _) => changes++;
        for (int i = 0; i < 100; i++) controls.Update(25, 100, false, false, false, false, true);
        Check(changes == 0, "repeated updates touched dependency properties");
        long start = Environment.TickCount64;
        for (int i = 1; i <= 100; i++)
            controls.Update(25 + i / 100d, 100, false, false, false, false, true);
        Check(changes <= 1 + (Environment.TickCount64 - start) / 1000, "ordinary progress was not throttled");

        controls.Update(73, 100, false, false, false, false, true);
        Check(info.ProgressValue == .73, "seek progress not immediate");
        controls.Update(73.5, 100, true, false, false, true, false);
        Check(info.ProgressState == TaskbarItemProgressState.Paused && info.ProgressValue == .735, "pause progress");
        Check(buttons[0].IsEnabled && buttons[1].IsEnabled && !buttons[2].IsEnabled, "last item controls");
        Check(buttons[1].Description == "播放" && !ReferenceEquals(buttons[1].ImageSource, pause.ImageSource),
            "play caption and glyph");
        foreach (var button in buttons) button.Command?.Execute(null);
        Check(previous == 1 && toggle == 2 && next == 1, "resuming and previous item");

        controls.Update(5, 0, false, false, false, false, false);
        Check(info.ProgressState == TaskbarItemProgressState.None && info.ProgressValue == 0 &&
              buttons[1].IsEnabled && ReferenceEquals(buttons[1], pause), "live playback without a fabricated percentage");
        controls.Update(5, 100, false, true, false, true, false);
        Check(info.ProgressState == TaskbarItemProgressState.Indeterminate && !buttons[1].IsEnabled, "busy state");
        pause.Command?.Execute(null);
        Check(toggle == 2 && buttons[0].IsEnabled, "loading blocks stale toggle but allows available navigation");
        controls.Update(5, 100, true, true, true, false, true);
        Check(info.ProgressState == TaskbarItemProgressState.Error && info.ProgressValue == .05 &&
              !buttons[1].IsEnabled && buttons[2].IsEnabled, "failure takes priority over busy");
        controls.Update(double.NaN, double.PositiveInfinity, false, false, true, false, false);
        Check(info.ProgressState == TaskbarItemProgressState.Error && info.ProgressValue == 1, "failure before first frame");
        controls.Update(double.NaN, 10, false, false, false, false, false);
        Check(info.ProgressState == TaskbarItemProgressState.None && info.ProgressValue == 0, "invalid playhead");
        controls.Update(-1, 10, false, false, false, false, false);
        Check(info.ProgressValue == 0, "negative timestamp");
        controls.Update(11, 10, false, false, false, false, false);
        Check(info.ProgressState == TaskbarItemProgressState.Normal && info.ProgressValue == 1, "end clamping");
        Console.WriteLine("PASS  taskbar · transport, progress, throttling, live, buffering and errors");
    }

    private static void Check(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException("Taskbar regression: " + reason);
    }
}
