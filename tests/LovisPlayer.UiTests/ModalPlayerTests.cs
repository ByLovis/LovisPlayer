using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Desktop.Services;
using LovisPlayer.Playback;

namespace LovisPlayer.UiTests;

internal static class ModalPlayerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(12);
    private enum Outcome { ClosePlayer, End, OpenAtEnd }

    internal static async Task RunAsync()
    {
        using var sheets = new OffscreenSheets();
        var profile = Directory.CreateTempSubdirectory("LovisPlayer-modal-");
        try
        {
            using var services = new PlayerServices(profile.FullName, new HttpClient(new LibraryHandler()));
            services.Settings.Player.Mute = true;
            services.Settings.Player.AutoNext = false;
            services.Settings.KeepHistory = false;
            foreach (var outcome in Enum.GetValues<Outcome>()) await ExerciseAsync(services, outcome);
        }
        finally { profile.Delete(recursive: true); }
        Console.WriteLine("PASS  Modal keyboard isolation, explicit close, black idle surface, EOF cancellation and file handoff.");
    }

    private static async Task ExerciseAsync(PlayerServices services, Outcome outcome)
    {
        var file = Path.Combine(AppContext.BaseDirectory, "Assets", "HDR10.mp4");
        var player = new PlayerWindow(services, [new PlayItem("测试片", file) { IsTest = true }], 0)
        {
            Width = 985,
            Height = 640,
            Left = -24000,
            Top = -24000,
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual
        };
        var playback = player.Dispatcher.InvokeAsync(player.ShowDialog);
        var closed = false;
        player.Closed += (_, _) => closed = true;
        try
        {
            await UntilAsync(() => player.OwnedWindows.OfType<PlayerOverlay>().Any());
            var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
            var engine = (MpvPlayer)typeof(PlayerWindow).GetProperty("Engine", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(player)!;
            await UntilAsync(() => ui.Timeline.Value > .1);
            Press(ui, Key.Space);
            await UntilAsync(() => engine.Snapshot.Paused);
            Press(ui, Key.Q);

            async Task<(Sheet Form, Task Work)> OpenAsync()
            {
                var button = ui.DrawerItems.Children.OfType<StackPanel>().SelectMany(row => row.Children.OfType<Button>())
                    .Single(b => AutomationProperties.GetName(b) == "添加链接");
                var open = ui.Dispatcher.InvokeAsync(() => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
                await UntilAsync(() => ui.OwnedWindows.OfType<Sheet>().Any(w => w.IsVisible));
                var sheet = ui.OwnedWindows.OfType<Sheet>().Single(w => w.IsVisible);
                Assert(OffscreenSheets.Hidden(sheet), "A player sheet left the test area.");
                return (sheet, open.Task);
            }

            var initial = await OpenAsync();
            double position = engine.Snapshot.Position;
            Press(ui, Key.Space);
            Press(ui, Key.Right);
            Press(ui, Key.I);
            await Task.Delay(180);
            Assert(engine.Snapshot.Paused && Math.Abs(engine.Snapshot.Position - position) < .1 &&
                ui.DrawerTitle.Text == "播放队列", "A focused dialog allowed playback shortcuts through.");
            Press(ui, Key.Escape);
            await initial.Work.WaitAsync(Timeout);
            Assert(!initial.Form.IsVisible && ui.Drawer.IsVisible && !closed,
                "An owner-routed Escape dismissed the wrong window.");

            var second = await OpenAsync();
            if (outcome != Outcome.ClosePlayer)
            {
                var eof = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                engine.Ended += _ => eof.TrySetResult();
                await engine.CommandAsync("seek", "15.3", "absolute+exact");
                await engine.SetAsync("pause", "no");
                await eof.Task.WaitAsync(Timeout);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert(!closed && second.Form.IsVisible, "EOF destroyed an active modal window.");
                IdleVideoTests.AssertBlack(player);
                if (outcome == Outcome.OpenAtEnd)
                {
                    // Simulate a forwarded local file completing its path checks during
                    // a native picker. The second request must wait for the dialog.
                    player.OpenAdditional([file]);
                    await Task.Delay(140);
                    Assert(second.Form.IsVisible && ui.NameLabel.Text == "测试片",
                        "A simultaneous open displaced an active prompt.");
                }
                Press(second.Form, Key.Escape);
            }
            else player.Close();
            await second.Work.WaitAsync(Timeout);
            if (outcome == Outcome.OpenAtEnd)
            {
                await UntilAsync(() => closed || ui.NameLabel.Text == Path.GetFileName(file) &&
                    !ui.Status.IsVisible && ui.Timeline.Value > .1);
                Assert(!closed && ui.Previous.IsEnabled, "EOF discarded a file opened while a prompt was active.");
                player.Close();
            }
            await playback.Task.WaitAsync(Timeout);
            Assert(closed && !second.Form.IsVisible && !ui.IsVisible, "An owned modal loop or player leaked.");
        }
        finally
        {
            foreach (var form in Application.Current.Windows.OfType<Sheet>().Where(OffscreenSheets.Hidden).ToList())
                if (form.IsVisible) form.Close();
            if (!closed) player.Close();
            await playback.Task.WaitAsync(Timeout);
        }
    }

    private static void Press(Window window, Key key)
    {
        var input = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), Environment.TickCount, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        };
        window.RaiseEvent(input);
    }

    private static async Task UntilAsync(Func<bool> ready)
    {
        var timer = Stopwatch.StartNew();
        while (!ready())
        {
            Assert(timer.Elapsed < Timeout, "Timed out waiting for a player modal state.");
            await Task.Delay(30);
        }
    }

    private static void Assert(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
    }
}
