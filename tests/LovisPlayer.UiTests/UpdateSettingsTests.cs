using System.Net;
using System.Net.Http.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

internal static partial class Program
{
    private sealed class UpdateFeed : HttpMessageHandler
    {
        private int _requests;
        internal int Requests => Volatile.Read(ref _requests);
        internal TaskCompletionSource ReleaseFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal HttpClient Client() => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Get ||
                request.RequestUri?.AbsoluteUri != "https://api.github.com/repos/ByLovis/LovisPlayer/releases/latest" ||
                request.Headers.Authorization != null || request.Headers.Contains("Cookie") || request.Headers.Contains("X-Emby-Token"))
                throw new TestFailure("Expected an anonymous request to the LovisPlayer release feed.");
            if (Interlocked.Increment(ref _requests) == 1)
            {
                await ReleaseFirst.Task.WaitAsync(ct);
                return new(HttpStatusCode.NotFound);
            }
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    tag_name = "v9.9.9",
                    html_url = "https://github.com/ByLovis/LovisPlayer/releases/tag/v9.9.9",
                    draft = false,
                    prerelease = false
                })
            };
        }
    }

    private static async Task VerifyUpdateSettingsAsync(MainWindow shell, string path, UpdateFeed feed)
    {
        await ClickAsync(shell, "关于");
        if (!Text(shell.Page, "© 2026 ByLovis  ·  GPL-3.0-or-later") ||
            !FindButtons(shell.Page, "查看源代码").Any(b => b.IsVisible))
            throw new TestFailure("About is missing the project license or source link.");
        CheckBox Automatic() => Descendants<CheckBox>(shell.Page).Single(c => AutomationProperties.GetName(c) == "启动时检查更新");
        Button CheckButton() => Descendants<Button>(shell.Page).Single(b => AutomationProperties.GetName(b) == "检查更新");
        bool ReleaseLink() => FindButtons(shell.Page, "查看发布页").Any(b => b.IsVisible);
        if (Automatic().IsChecked != false || new SettingsStore(path).Value.AutoCheckUpdates || feed.Requests != 0 || ReleaseLink())
            throw new TestFailure("Update checks must be opt-in, including when opening About.");

        Fire(CheckButton());
        await Until(() => feed.Requests > 0);
        // Simulate a second activation queued before the disabled state reached the screen.
        Fire(CheckButton());
        if (CheckButton().IsEnabled || !CheckButton().IsVisible || feed.Requests != 1)
            throw new TestFailure("The manual check stayed interactive or sent duplicate requests.");
        feed.ReleaseFirst.SetResult();
        await Until(() => Text(shell.Page, "未找到公开的正式版") && CheckButton().IsEnabled);
        if (ReleaseLink()) throw new TestFailure("A missing release exposed a link.");

        await ClickAsync(shell, "检查更新");
        await Until(() => Text(shell.Page, "9.9.9") && ReleaseLink() && CheckButton().IsEnabled);
        if (feed.Requests != 2 || Text(shell.Page, "未找到公开的正式版"))
            throw new TestFailure("Retrying a failed release query kept stale status.");
        Automatic().IsChecked = true;
        await Idle(shell);
        if (!new SettingsStore(path).Value.AutoCheckUpdates || feed.Requests != 2)
            throw new TestFailure("Opting into startup checks did not persist or started another manual query.");
        await CaptureAsync(shell, "settings-updates");
        Console.WriteLine("PASS  About, opt-in updates, disabled in-flight check, missing release, retry and version link.");
    }

    private static async Task VerifyUpdateStartupAsync(string path, UpdateFeed feed)
    {
        // Reload the saved opt-in as two new launches, just inside and outside the daily window.
        foreach (int hours in new[] { 23, 25 })
        {
            using var app = new PlayerServices(path, new HttpClient(new LibraryHandler()), updatesHttp: feed.Client());
            if (!app.Settings.AutoCheckUpdates) throw new TestFailure("Startup lost the saved update preference.");
            var last = DateTimeOffset.UtcNow.AddHours(-hours);
            app.Settings.LastUpdateCheckUtc = last;
            app.Save();
            int before = feed.Requests;
            var shell = new MainWindow(app)
            {
                Left = -24000,
                Top = -24000,
                WindowStartupLocation = WindowStartupLocation.Manual,
                ShowInTaskbar = false,
                ShowActivated = false
            };
            try
            {
                shell.Show();
                await Idle(shell);
                if (hours == 23)
                {
                    await ClickAsync(shell, "设置");
                    await ClickAsync(shell, "关于");
                    if (!Text(shell.Page, "9.9.9") || !FindButtons(shell.Page, "查看发布页").Any(b => b.IsVisible))
                        throw new TestFailure("The persisted release disappeared on the next launch.");
                    await Task.Delay(3000);
                    if (feed.Requests != before || app.Settings.LastUpdateCheckUtc != last)
                        throw new TestFailure("A recent startup check did not suppress a second request.");
                }
                else
                {
                    await Until(() => feed.Requests > before && app.Settings.LastUpdateCheckUtc > last);
                    if (feed.Requests != before + 1 || new SettingsStore(path).Value.LastUpdateCheckUtc != app.Settings.LastUpdateCheckUtc)
                        throw new TestFailure("The due startup check did not persist a new timestamp exactly once.");
                }
            }
            finally { shell.Close(); }
        }
        Console.WriteLine("PASS  Startup update preference and daily check across independent launches at 23h and 25h.");
    }
}
