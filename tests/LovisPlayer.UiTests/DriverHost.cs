using System.Windows;
using System.Windows.Controls.Primitives;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

/// <summary>Expose the real shell to a process-scoped UI driver without touching the user's desktop profile.</summary>
internal static class DriverHost
{
    public static async Task RunAsync(bool playback)
    {
        var root = Directory.CreateTempSubdirectory("LovisPlayer-driver-");
        try
        {
            var library = new LibraryHandler();
            if (!playback) library.UseTitleArt();
            using var services = new PlayerServices(root.FullName, new HttpClient(library));
            services.Settings.ReportProgress = false;
            services.Settings.Player.Mute = true;
            string label = $"LovisPlayer · 离线测试 · {Environment.ProcessId}";
            Window window = playback ? CreatePlayer(services, label, root.FullName) : CreateShell(services, label);
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = Math.Min(-12000, SystemParameters.VirtualScreenLeft - 3000);
            window.Top = Math.Min(-12000, SystemParameters.VirtualScreenTop - 3000);
            window.ShowInTaskbar = window.ShowActivated = false;
            window.Width = 1290;
            window.Height = 838;
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int clicks = 0, edits = 0;
            if (window is MainWindow shell) shell.SearchField.TextChanged += (_, _) => edits++;
            window.Closed += (_, _) => closed.TrySetResult();
            window.Show();
            try
            {
                Window controls = window;
                if (playback)
                {
                    var overlay = window.OwnedWindows.OfType<PlayerOverlay>().Single();
                    controls = overlay;
                    overlay.Title = label + " · 控制栏";
                    await PauseSampleAsync(overlay);
                }
                controls.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((_, _) => clicks++), true);
                Console.WriteLine($"READY  {controls.Title}");
                await closed.Task.WaitAsync(TimeSpan.FromMinutes(5));
            }
            finally
            {
                if (!closed.Task.IsCompleted) window.Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
                Console.WriteLine($"Driver events: clicks={clicks}, search changes={edits}.");
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private static MainWindow CreateShell(PlayerServices services, string label)
    {
        var source = LibraryHandler.CreateSource();
        services.Settings.Sources.Add(source);
        services.Select(source);
        return new MainWindow(services) { Title = label };
    }

    private static PlayerWindow CreatePlayer(PlayerServices services, string label, string root)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Assets", "HDR10.mp4");
        services.Settings.KeepHistory = false;
        services.Settings.Player.Skip = SkipMode.Delayed;
        services.Settings.Player.IntroSeconds = 6;
        string Subtitle(string name, string line)
        {
            string file = Path.Combine(root, name + ".srt");
            File.WriteAllText(file, $"1\n00:00:00,000 --> 00:00:15,900\n{line}\n");
            return file;
        }
        var sample = new PlayItem(label, path)
        {
            Subtitles = [Subtitle("中文", "主字幕位置测试"), Subtitle("English", "Secondary subtitle position")]
        };
        return new PlayerWindow(services, [sample], 0);
    }

    private static async Task PauseSampleAsync(PlayerOverlay overlay)
    {
        // Start on a decoded frame with controls visible. Exclude this fixture setup from driver clicks.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (overlay.Timeline.Value < .5) await Task.Delay(40, timeout.Token);
        overlay.Toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        while (!Equals(overlay.Toggle.Content, Glyph.PlaySolid)) await Task.Delay(40, timeout.Token);
    }
}
