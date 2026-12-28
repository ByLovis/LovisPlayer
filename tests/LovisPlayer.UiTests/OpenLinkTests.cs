using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

internal static partial class Program
{
    // --open-link takes one real HTTPS media URL on stdin. No clipboard, saved
    // profile, desktop input, or network handler is shared with this test.
    private static async Task OpenLinkAsync(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length != 0 || uri.IsLoopback)
            throw new TestFailure("A remote HTTPS media link is required.");

        var root = Directory.CreateTempSubdirectory("LovisPlayer-open-link-");
        try
        {
            using var app = new PlayerServices(root.FullName);
            app.Settings.Player = new() { Mute = true, Volume = 0, Resume = false, AutoNext = false, BufferMb = 32 };
            app.Settings.AutoCheckUpdates = app.Settings.ReportProgress = app.Settings.Danmaku.Enabled = false;
            app.Settings.KeepHistory = true; // Verify that a link still requires per-item consent.
            using var sheets = new OffscreenSheets();
            var shell = new MainWindow(app) { Width = 1290, Height = 838 };
            OffscreenSheets.HideFromDesktop(shell);
            shell.Show();
            try
            {
                await Idle(shell);
                await CheckLogSwitchAsync(shell, app);
                await SubmitLinkAsync(shell, url);
                await Until(() => Application.Current.Windows.OfType<PlayerWindow>().Any(),
                    () => "Submitting a valid link did not open a player.");
                var player = Application.Current.Windows.OfType<PlayerWindow>().Single();
                await Until(() => player.OwnedWindows.OfType<PlayerOverlay>().Any());
                var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
                if (player.ShowActivated || player.ShowInTaskbar || player.Left + player.Width >= SystemParameters.VirtualScreenLeft)
                    throw new TestFailure("The player left the background test area.");

                var timer = Stopwatch.StartNew();
                while (player.State is not { Started: true, Position: > 1.5, DecodedAspect: > 0 })
                {
                    if (ui.ErrorButtons.IsVisible || player.IsClosing || timer.Elapsed.TotalSeconds > 65)
                        throw new TestFailure("The remote link did not produce video playback.");
                    await Task.Delay(50);
                }
                if (!player.State.Muted || player.State.Volume != 0 || shell.IsVisible)
                    throw new TestFailure("The link did not inherit mute, zero volume or shell visibility.");
                player.Reveal();
                Fire(ui.GoBack);
                await Until(() => shell.IsVisible && !Application.Current.Windows.OfType<PlayerWindow>().Any());
                if (ui.IsVisible || app.Settings.History.Count != 0 || new SettingsStore(root.FullName).Value.History.Count != 0)
                    throw new TestFailure("Player controls or playback history survived a private link.");

                await app.Log.FlushAsync();
                var events = new HashSet<string?>();
                foreach (string path in Directory.EnumerateFiles(app.Log.DirectoryPath, "events-*.jsonl"))
                    foreach (string line in File.ReadLines(path))
                    {
                        if (line.Contains(uri.Host, StringComparison.OrdinalIgnoreCase) || line.Contains(url, StringComparison.Ordinal))
                            throw new TestFailure("The link was exposed in diagnostics.");
                        events.Add(JsonSerializer.Deserialize<JsonElement>(line).GetProperty("event").GetString());
                    }
                if (!events.Contains(nameof(DiagnosticEvent.PlaybackStarted)) ||
                    !events.Contains(nameof(DiagnosticEvent.PlaybackStopped)) || events.Contains(nameof(DiagnosticEvent.PlaybackError)))
                    throw new TestFailure("Missing or failed playback lifecycle after re-enabling diagnostics.");
                Console.WriteLine("PASS  Toolbar link, validation, muted video, return, private history and About logging switch.");
            }
            catch
            {
                await DiagnosticLogChecks.PrintStagesAsync(app.Log);
                throw;
            }
            finally
            {
                foreach (var player in Application.Current.Windows.OfType<PlayerWindow>().ToArray())
                    if (!player.IsClosing) player.Close();
                await Until(() => !Application.Current.Windows.OfType<PlayerWindow>().Any());
                shell.Close();
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task CheckLogSwitchAsync(MainWindow shell, PlayerServices app)
    {
        await ClickAsync(shell, "设置");
        await ClickAsync(shell, "关于");
        var toggle = Descendants<CheckBox>(shell.Page).Single(c => AutomationProperties.GetName(c) == "记录诊断日志");
        if (!toggle.IsVisible || toggle.IsChecked != true || !app.Log.Enabled ||
            UIElementAutomationPeer.CreatePeerForElement(toggle)?.GetPattern(PatternInterface.Toggle) is not IToggleProvider provider)
            throw new TestFailure("Missing or inaccessible diagnostic switch in About.");
        foreach (bool enabled in new[] { false, true })
        {
            provider.Toggle();
            await Idle(shell);
            var saved = new SettingsStore(app.Store.DirectoryPath);
            if (toggle.IsChecked != enabled || app.Log.Enabled != enabled || app.Settings.DiagnosticLoggingEnabled != enabled ||
                saved.LoadWarning != null || saved.Value.DiagnosticLoggingEnabled != enabled)
                throw new TestFailure("The diagnostic switch was not applied and saved.");
        }
    }

    private static async Task SubmitLinkAsync(MainWindow shell, string url)
    {
        var open = shell.OpenLinkButton;
        if (!open.IsVisible || !open.IsEnabled || AutomationProperties.GetName(open) != "播放链接" ||
            AutomationProperties.GetAcceleratorKey(open) != "Ctrl+U")
            throw new TestFailure("Missing top bar link control or shortcut.");
        Sheet? Active() => shell.OwnedWindows.OfType<Sheet>().SingleOrDefault(w => w.IsVisible);
        var pending = shell.Dispatcher.InvokeAsync(() => Fire(open)).Task;
        try
        {
            await Until(() => Active() != null || pending.IsCompleted);
            var sheet = Active() ?? throw new TestFailure("The top bar did not open the link dialog.");
            if (sheet.Title != "播放链接" || !OffscreenSheets.Hidden(sheet))
                throw new TestFailure("Unexpected or visible link dialog.");
            sheet.UpdateLayout();
            var field = Descendants<TextBox>(sheet.Body).Single(t => AutomationProperties.GetName(t) == "视频或直播地址");
            var remember = Descendants<CheckBox>(sheet.Body).Single(c => AutomationProperties.GetName(c) == "将链接和进度保存到播放历史");
            var play = FindButtons(sheet, "播放").Single();
            if (remember.IsChecked != false || !remember.IsVisible || !play.IsDefault || field.Text.Length != 0 ||
                UIElementAutomationPeer.CreatePeerForElement(field)?.GetPattern(PatternInterface.Value) is not IValueProvider input)
                throw new TestFailure("Invalid default link form state.");
            Fire(play);
            if (!sheet.IsVisible || !play.IsEnabled || !Text(sheet, "请输入视频或直播地址"))
                throw new TestFailure("An empty link bypassed validation.");
            input.SetValue(url);
            if (field.Text != url) throw new TestFailure("The entered link was changed or truncated.");
            Fire(play);
            if (sheet.IsVisible) throw new TestFailure("The dialog rejected a remote video link.");
        }
        finally
        {
            Active()?.Close();
            await pending.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
}
