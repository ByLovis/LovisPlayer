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

/// <summary>Optional live rendering check. The local chart is renamed with a fixed public title.
/// Never reads an existing profile or emits endpoint, path, IDs, text or screenshot.</summary>
internal static class DanmuRenderTests
{
    internal static async Task RunAsync(string address)
    {
        DanmuApi.ServiceRoot(address);
        var root = Directory.CreateTempSubdirectory("LovisPlayer-dm-ui-");
        try
        {
            string path = Path.Combine(root.FullName, "葬送的芙莉莲 S01E01.mp4");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Assets", "HDR10.mp4"), path);
            using var services = new PlayerServices(root.FullName, new HttpClient(new LibraryHandler()));
            services.Settings.Player.Mute = true;
            services.Settings.ReportProgress = services.Settings.KeepHistory = false;
            var dm = services.Settings.Danmaku;
            dm.Enabled = dm.AllowFileNames = dm.AutoLoad = true;
            dm.ApiAddress = address;
            var player = new PlayerWindow(services, [PlayItem.Direct(path)], 0)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Width = 1150,
                Height = 660,
                Left = -22000,
                Top = -22000,
                ShowInTaskbar = false,
                ShowActivated = false
            };
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.Closed += (_, _) => closed.TrySetResult();
            player.Show();
            try
            {
                var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
                var timer = Stopwatch.StartNew();
                async Task WaitAsync(Func<bool> predicate)
                {
                    while (!predicate())
                    {
                        if (ui.ErrorButtons.IsVisible || closed.Task.IsCompleted || timer.Elapsed.TotalSeconds > 105)
                            throw new TimeoutException();
                        await Task.Delay(40);
                    }
                }
                await WaitAsync(() => ui.Timeline.Value > .15);
                ui.Toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitAsync(() => Equals(ui.Toggle.Content, Glyph.PlaySolid));
                await WaitAsync(() => ui.Danmaku.Count > 0);
                ui.Timeline.Value = 9;
                await WaitAsync(() => VisualTreeHelper.GetChildrenCount(ui.Danmaku) > 0);
                ui.Comments.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var slider = ui.DrawerItems.Children.OfType<Slider>().Single(s => AutomationProperties.GetName(s) == "垂直位置");
                double Top() => VisualTreeHelper.GetOffset((Visual)VisualTreeHelper.GetChild(ui.Danmaku, 0)).Y;
                slider.Value = 0;
                await Task.Delay(180);
                var y = Top();
                slider.Value = 85;
                await WaitAsync(() => dm.Position > .8 && Top() > y + 10);
                Console.WriteLine($"PASS  Live danmu_api → player: {ui.Danmaku.Count} timed, " +
                    $"{VisualTreeHelper.GetChildrenCount(ui.Danmaku)} on screen, vertical move {Top() - y:F0} DIP.");
            }
            finally
            {
                dm.ApiAddress = "";
                if (!closed.Task.IsCompleted) player.Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
            }
        }
        finally { root.Delete(recursive: true); }
    }
}
