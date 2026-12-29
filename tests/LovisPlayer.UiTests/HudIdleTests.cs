using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

internal static class HudIdleTests
{
    internal static async Task RunAsync()
    {
        var timer = new HudIdle();
        timer.Restart(10);
        Require(!timer.ShouldHide(12.999, false) && timer.ShouldHide(13, false), "Three-second boundary");
        timer.SetInactive(true, 20);
        Require(!timer.ShouldHide(21.999, false) && timer.ShouldHide(22, false), "Two-second focus boundary");
        timer.SetOutside(true, 30);
        timer.SetInactive(false, 31);
        Require(!timer.ShouldHide(32.999, false) && timer.ShouldHide(33, false), "Pointer outside player");
        timer.SetOutside(false, 40);
        Require(!timer.ShouldHide(50, true) && !timer.ShouldHide(57, true) && !timer.ShouldHide(58, false) &&
            !timer.ShouldHide(60.999, false) && timer.ShouldHide(61, false), "Control interaction and release");
        timer.Restart(70);
        timer.SetInactive(false, 72);
        Require(timer.ShouldHide(73, false), "Internal focus transfer reset the deadline");
        timer.Restart(80);
        timer.Anchor(new Point(100, 100));
        for (int i = 0; i < 200; i++)
            Require(!timer.Moved(new Point(100 + i % 7 - 3, 100 + i % 5 - 2)), "Pointer jitter accumulated");
        Require(!timer.Moved(new Point(108, 100)) && !timer.Moved(new Point(111, 100)) &&
            timer.Moved(new Point(112, 100)), "Slow pointer movement never crossed the wake threshold");
        Require(!timer.Moved(new Point(112, 100)) && timer.Moved(new Point(121, 109)),
            "Stationary or diagonal movement misclassified");
        Require(timer.ShouldHide(83, false, controlFocused: true), "Restored focus held the toolbar open");
        timer.KeyboardNavigation = true;
        Require(!timer.ShouldHide(84, false, controlFocused: true), "Tab navigation lost the toolbar");
        timer.SetInactive(true, 85);
        Require(timer.ShouldHide(87, false, controlFocused: true), "Inactive window retained a stale keyboard hold");
        timer.SetInactive(false, 90);
        timer.KeyboardNavigation = true;
        Require(!timer.Moved(new Point(122, 109)) && timer.KeyboardNavigation &&
            timer.Moved(new Point(134, 109)) && !timer.KeyboardNavigation, "Pointer takeover of keyboard navigation");

        var profile = Directory.CreateTempSubdirectory("LovisPlayer-hud-idle-");
        try
        {
            using var app = new PlayerServices(profile.FullName, new HttpClient(new LibraryHandler()));
            app.Settings.Player = new PlaybackOptions { Volume = 0, Mute = true, Resume = false };
            app.Settings.KeepHistory = app.Settings.ReportProgress = app.Settings.Danmaku.Enabled = false;
            string movie = Path.Combine(AppContext.BaseDirectory, "Assets", "HDR10.mp4");
            var player = new PlayerWindow(app, [new("静音测试", movie) { IsTest = true }], 0)
            {
                Width = 960,
                Height = 540,
                ShowActivated = false,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual
            };
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.Closed += (_, _) => closed.TrySetResult();
            try
            {
                var display = PlayerPerformanceTests.PreparePrimary(player);
                player.Show();
                var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
                static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                void Pointer(RoutedEvent kind) => ui.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
                { RoutedEvent = kind, Source = ui });

                async Task Until(Func<bool> predicate, string label)
                {
                    var watch = Stopwatch.StartNew();
                    while (!predicate())
                    {
                        if (watch.Elapsed.TotalSeconds > 7 || closed.Task.IsCompleted || ui.ErrorButtons.IsVisible)
                            throw new TimeoutException($"Timeout at {label}.");
                        await Task.Delay(15);
                    }
                }

                async Task ExpectHide(Action action, int seconds, string label)
                {
                    var time = Stopwatch.StartNew();
                    action();
                    Require(ui.Bottom.IsVisible && ui.TopBar.IsVisible, label + " initially visible");
                    await Until(() => !ui.Bottom.IsVisible, label);
                    var elapsed = time.Elapsed.TotalSeconds;
                    Require(!ui.TopBar.IsVisible && !ui.NetworkBadge.IsVisible &&
                        elapsed >= seconds - .02 && elapsed < seconds + .65, $"{label} hid at {elapsed:F3}s");
                    Console.WriteLine($"  {label} {elapsed:F3}s (target {seconds}s).");
                }

                await Until(() => player.State.Position > .2 && ui.Timeline.IsEnabled, "start");
                await ExpectHide(player.Reveal, 3, "Still pointer");
                Pointer(Mouse.MouseLeaveEvent);
                player.MoveHudPointer(new(220, 230));
                player.MoveHudPointer(new(222, 231));
                Require(!ui.Bottom.IsVisible, "Entering the player or a slight move woke the HUD");
                player.MoveHudPointer(new(232, 230));
                Require(ui.Bottom.IsVisible && ui.TopBar.IsVisible, "Deliberate movement did not wake the HUD");
                Pointer(Mouse.MouseEnterEvent);
                await Task.Delay(360);
                await ExpectHide(() => Pointer(Mouse.MouseLeaveEvent), 2, "Pointer left");
                Pointer(Mouse.MouseEnterEvent);
                Click(ui.Toggle);
                await Until(() => player.State.Paused, "pause");
                Click(ui.OptionsButton);
                await Task.Delay(3230);
                Require(ui.Drawer.IsVisible && ui.Bottom.IsVisible, "Open settings lost controls");
                await ExpectHide(() => Click(ui.CloseDrawer), 3, "After closing settings while paused");
                // Emulate a missed MouseUp without touching the system pointer.
                var blank = new Point(ui.ActualWidth / 2, 8);
                await ExpectHide(() => Require(player.BeginSurfacePress(blank, 1), "Toolbar margin press"),
                    3, "Stale surface press");
                player.EndSurfacePress(blank);
                player.Reveal();
                ui.Volume.BeginGesture(12);
                await Task.Delay(3270);
                Require(ui.Volume.IsScrubbing && ui.Bottom.IsVisible, "Long volume gesture lost controls");
                await ExpectHide(() => ui.Volume.EndGesture(18), 3, "After volume release");
                Require(player.State.Paused, "HUD timers resumed playback");
                PlayerPerformanceTests.CheckPrimary(player, ui, display);
                Console.WriteLine("PASS  HUD idle, focus loss, pointer leave, settings, gesture hold and restart.");
            }
            finally
            {
                if (!closed.Task.IsCompleted) player.Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(12));
            }
        }
        finally { profile.Delete(true); }
    }

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }
}
