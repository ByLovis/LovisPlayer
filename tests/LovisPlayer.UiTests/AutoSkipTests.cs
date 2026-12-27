using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

/// <summary>Exercise the real skip overlay and mpv clock without moving or capturing the desktop pointer.</summary>
internal static class AutoSkipTests
{
    private const int Intro = 8;
    private const int Credits = 2;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static async Task RunAsync()
    {
        var profile = Directory.CreateTempSubdirectory("LovisPlayer-auto-skip-");
        try
        {
            using var app = new PlayerServices(profile.FullName, new HttpClient(new LibraryHandler()));
            app.Settings.Player = new PlaybackOptions
            {
                Volume = 0,
                Mute = true,
                Resume = false,
                AutoNext = false,
                Skip = SkipMode.Delayed,
                IntroSeconds = Intro,
                CreditsSeconds = Credits
            };
            app.Settings.KeepHistory = app.Settings.ReportProgress = app.Settings.Danmaku.Enabled = false;
            string sample = Path.Combine(AppContext.BaseDirectory, "Assets", "HDR10.mp4");
            var queue = Enumerable.Range(1, 6).Select(n => new PlayItem($"自动跳过测试 {n}", sample)).ToArray();
            var player = new PlayerWindow(app, queue, 0)
            {
                Width = 980,
                Height = 570,
                Left = -22000,
                Top = -22000,
                WindowStartupLocation = WindowStartupLocation.Manual,
                ShowActivated = false,
                ShowInTaskbar = false
            };
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.Closed += (_, _) => closed.TrySetResult();
            player.Show();
            try { await ExerciseAsync(player, player.OwnedWindows.OfType<PlayerOverlay>().Single(), app.Settings.Player); }
            finally
            {
                if (!closed.Task.IsCompleted) player.Close();
                await closed.Task.WaitAsync(Timeout);
            }
        }
        finally { profile.Delete(recursive: true); }
    }

    private static async Task ExerciseAsync(PlayerWindow player, PlayerOverlay ui, PlaybackOptions settings)
    {
        async Task UntilAsync(Func<bool> ready, string failure)
        {
            var timer = Stopwatch.StartNew();
            while (!ready())
            {
                if (!player.IsVisible || ui.ErrorButtons.IsVisible || timer.Elapsed > Timeout)
                    throw new InvalidOperationException($"{failure} {ui.NameLabel.Text}, position {player.State.Position:F2}.");
                await Task.Delay(25);
            }
        }

        bool Counting() => ui.SkipCountdown.IsVisible && !string.IsNullOrWhiteSpace(ui.SkipCountdown.Text);
        bool AtTarget() => !ui.Skip.IsVisible && !player.State.Seeking && Math.Abs(player.State.Position - Intro) < .5;

        async Task OpeningAsync(bool advance, bool inspectChapters = false)
        {
            long previous = advance ? player.State.LoadId : 0;
            if (advance) Press(ui, Key.PageDown);
            if (inspectChapters)
            {
                // Open while the next item is still loading. Its timeline should populate
                // the existing drawer without replacing the focused mode selector.
                Press(ui, Key.C);
                var mode = ui.DrawerItems.Children.OfType<ComboBox>().Single();
                await UntilAsync(() => player.State.LoadId != previous && ui.DrawerItems.Children.OfType<TextBlock>()
                    .Any(t => t.Text.StartsWith("片头", StringComparison.Ordinal) && t.Text.Contains("00:08")),
                    "The open chapter drawer did not receive the next item's skip ranges.");
                Check(ReferenceEquals(mode, ui.DrawerItems.Children.OfType<ComboBox>().Single()),
                    "Refreshing chapters replaced the skip mode selector.");
                Press(ui, Key.Escape);
            }
            await UntilAsync(() => player.State.LoadId != previous && player.State.Started &&
                player.State.Position > .08 && ui.AcceptSkip.IsVisible && ui.DismissSkip.IsVisible && Counting(),
                "The automatic opening did not show both actions and a countdown.");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(Equals(ui.AcceptSkip.Content, "跳过片头") && player.State.Position < 2,
                "The opening was consumed before the prompt could be used.");
            Check(ui.SkipFill.IsVisible && !ui.SkipFill.IsHitTestVisible && ui.SkipFill.Clip?.Bounds.Size == ui.Skip.RenderSize &&
                ui.SkipFillScale.ScaleX is >= 0 and < .5, "The opening retained progress or lost its clipped fill.");
            CheckHit(ui, ui.AcceptSkip);
            CheckHit(ui, ui.DismissSkip);
        }

        async Task NoJumpAsync(string action)
        {
            await UntilAsync(() => !ui.Skip.IsVisible, $"{action} left the prompt visible.");
            await UntilAsync(() => player.State.Position >= 3.45, $"{action} stalled playback.");
            Check(player.State.Position < Intro - 1 && !ui.Skip.IsVisible && !Counting(),
                $"{action} left the automatic skip armed.");
        }

        // Hold a paused opening longer than the entire automatic delay, then resume it.
        await OpeningAsync(false);
        await UntilAsync(() => ui.SkipFillScale.ScaleX >= .12, "The countdown did not start filling.");
        Press(ui, Key.Space);
        await UntilAsync(() => player.State.Paused, "Could not pause the countdown.");
        await Task.Delay(230);
        double pausedAt = player.State.Position;
        string frozen = ui.SkipCountdown.Text;
        double frozenFill = ui.SkipFillScale.ScaleX;
        await Program.CaptureAsync(ui, "automatic-skip");
        await Task.Delay(3100);
        Check(player.State.Paused && Math.Abs(player.State.Position - pausedAt) < .15 &&
            ui.AcceptSkip.IsVisible && ui.SkipCountdown.Text == frozen &&
            ui.SkipFillScale.ScaleX == frozenFill && !ui.SkipFillScale.HasAnimatedProperties,
            "Pause consumed the opening or its countdown.");
        var resumed = Stopwatch.StartNew();
        Press(ui, Key.Space);
        await UntilAsync(() => Counting() && ui.SkipCountdown.Text != frozen, "The countdown did not advance after resume.");
        await UntilAsync(() => ui.SkipFillScale.ScaleX >= .78, "Fill failed to resume.");
        await UntilAsync(AtTarget, "The timer did not skip to the end of the opening.");
        Check(!ui.SkipFill.IsVisible && !ui.SkipFillScale.HasAnimatedProperties, "The hidden countdown retained an animation.");
        Check(resumed.Elapsed.TotalSeconds is > 1.6 and < 4.6, "Automatic skip included paused time or reached the target naturally.");

        // Land just before short credits so normal playback, not a seek, enters the cue.
        ui.Timeline.Value = player.State.Duration - Credits - .4;
        await UntilAsync(() => Counting() && Equals(ui.AcceptSkip.Content, "跳过片尾"),
            "Short credits did not expose an automatic action.");
        Check(char.GetNumericValue(ui.SkipCountdown.Text[0]) is 1 or 2,
            "A three-second countdown outlasted a two-second ending.");

        // Change only the WPF pressed state. Sending a real mouse-down here would steal capture.
        await OpeningAsync(true, inspectChapters: true);
        var pressed = typeof(ButtonBase).GetProperty(nameof(ButtonBase.IsPressed))!;
        pressed.SetValue(ui.AcceptSkip, true);
        try
        {
            await Task.Delay(200);
            string held = ui.SkipCountdown.Text;
            double heldFill = ui.SkipFillScale.ScaleX;
            double position = player.State.Position;
            await Task.Delay(1150);
            Check(ui.AcceptSkip.IsPressed && ui.AcceptSkip.IsVisible && ui.SkipCountdown.Text == held &&
                ui.SkipFillScale.ScaleX == heldFill && player.State.Position > position + .5,
                "Holding the skip button consumed the timer or paused the movie.");
            CheckHit(ui, ui.AcceptSkip);
        }
        finally { pressed.SetValue(ui.AcceptSkip, false); }
        Click(ui.AcceptSkip);
        Check(!ui.Skip.IsVisible, "The skip click was lost on release.");
        await UntilAsync(AtTarget, "The skip click did not reach mpv.");

        await OpeningAsync(true);
        Click(ui.DismissSkip);
        await NoJumpAsync("Dismiss");

        await OpeningAsync(true);
        SetMode(ui, SkipMode.Off);
        await NoJumpAsync("Disabling skip");
        Press(ui, Key.Space);
        await UntilAsync(() => player.State.Paused, "Could not pause before re-enabling skip.");
        SetMode(ui, SkipMode.Delayed);
        await UntilAsync(() => ui.AcceptSkip.IsVisible, "Re-enabling delayed skip lost the opening.");
        Press(ui, Key.Enter);
        await UntilAsync(AtTarget, "Enter did not skip a paused opening.");
        Check(player.State.Paused, "Enter unexpectedly resumed the movie.");

        // A deliberate seek into untouched credits must offer a manual action only.
        ui.Timeline.Value = player.State.Duration - Credits / 2d;
        await UntilAsync(() => !player.State.Seeking && ui.AcceptSkip.IsVisible &&
            Equals(ui.AcceptSkip.Content, "跳过片尾"), "A manual seek suppressed the untouched credits prompt.");
        Check(!Counting() && !ui.SkipFill.IsVisible && player.State.Paused, "A deliberate seek armed another automatic jump.");

        // Start a fresh title with immediate skip and a long ending. The countdown
        // should run for three seconds, not for the entire duration of the credits.
        settings.CreditsSeconds = 6;
        settings.AutoNext = true;
        SetMode(ui, SkipMode.Auto);
        long item = player.State.LoadId;
        Press(ui, Key.PageDown);
        await UntilAsync(() => player.State.LoadId != item && player.State.Started, "The immediate mode sample did not load.");
        var immediate = Stopwatch.StartNew();
        await UntilAsync(AtTarget, "Immediate mode did not skip the opening.");
        Check(immediate.Elapsed.TotalSeconds < 1.8 && !Counting(), "Immediate and delayed skips behaved the same.");
        SetMode(ui, SkipMode.Delayed);
        foreach (double speed in new[] { 1.1, 1.25, 1.5 })
        {
            Press(ui, Key.OemCloseBrackets);
            await UntilAsync(() => Math.Abs(player.State.Speed - speed) < .01, "Could not change speed before credits.");
        }
        ui.Timeline.Value = player.State.Duration - settings.CreditsSeconds - .6;
        await UntilAsync(() => Counting() && Equals(ui.AcceptSkip.Content, "跳过片尾"),
            "The long ending did not enter the countdown.");
        var delay = Stopwatch.StartNew();
        Check(ui.SkipCountdown.Text == "3 秒", "The long ending did not start at three seconds.");
        await UntilAsync(() => ui.SkipFillScale.ScaleX is > .42 and < .75, "The ending did not fill progressively.");
        await Program.CaptureAsync(ui, "delayed-credits", 0);
        CheckHit(ui, ui.AcceptSkip);
        CheckHit(ui, ui.DismissSkip);
        item = player.State.LoadId;
        await UntilAsync(() => !ui.Skip.IsVisible, "Delayed credits did not advance the queue.");
        Check(delay.Elapsed.TotalSeconds is > 2.65 and < 3.65, $"Credits took {delay.Elapsed.TotalSeconds:F2} seconds.");
        Console.WriteLine($"  Delayed credits at 1.5× · {delay.Elapsed.TotalSeconds:F2} s until skip.");
        await UntilAsync(() => player.State.LoadId != item && Counting(), "New opening lost its own countdown.");
        Check(ui.SkipFillScale.ScaleX is >= 0 and < .4, "New opening inherited the previous fill.");
        Click(ui.DismissSkip);
        Console.WriteLine("PASS  Delayed and immediate skips, animated fill, pause, hold, dismiss, Off, Enter, seek and next item.");
    }

    private static void CheckHit(PlayerOverlay ui, Button button)
    {
        foreach (double fraction in new[] { .2, .5, .8 })
        {
            var point = button.TranslatePoint(new Point(button.ActualWidth * fraction, button.ActualHeight / 2), ui);
            Check(ui.InputHitTest(point) is DependencyObject hit && (hit == button || button.IsAncestorOf(hit)),
                $"{button.Name} was obstructed at {fraction:P0}.");
        }
    }

    private static void SetMode(PlayerOverlay ui, SkipMode mode)
    {
        Press(ui, Key.C);
        var selector = ui.DrawerItems.Children.OfType<ComboBox>().Single();
        Check(selector.Items.Cast<string>().SequenceEqual(["仅提示", "延迟跳过", "自动跳过", "关闭"]),
            "Unexpected skip mode labels or order.");
        selector.SelectedIndex = Array.IndexOf(PlayerLabels.SkipModes, mode);
        Press(ui, Key.Escape);
    }

    private static void Press(PlayerOverlay ui, Key key)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(ui), Environment.TickCount, key)
        { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        ui.RaiseEvent(args);
        Check(args.Handled, $"The player did not handle {key}.");
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
