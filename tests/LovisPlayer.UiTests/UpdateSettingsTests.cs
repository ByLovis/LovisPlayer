using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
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
        private const string Download = "https://github.com/ByLovis/LovisPlayer/releases/download/v9.9.9/";
        private const string Setup = "LovisPlayer-9.9.9-Setup-x64.exe";
        private const string Sums = "SHA256SUMS.txt";
        // Deliberately non-executable. The UI test stops at the installation prompt.
        private static readonly byte[] Installer = new byte[128 * 1024];
        private static readonly byte[] Manifest = Encoding.ASCII.GetBytes($"{Hash(Installer)}  {Setup}\n");
        private int _requests, _manifests, _installers;
        internal int Requests => Volatile.Read(ref _requests);
        internal int Manifests => Volatile.Read(ref _manifests);
        internal int Installers => Volatile.Read(ref _installers);
        internal volatile bool Waiting, Cancelled;
        internal TaskCompletionSource ReleaseFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal HttpClient Client() => new(this, disposeHandler: false);

        private static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

        private static object Asset(string name, byte[] data) => new
        {
            name,
            browser_download_url = Download + name,
            state = "uploaded",
            size = data.Length,
            digest = "sha256:" + Hash(data)
        };

        private sealed class SlowInstaller(UpdateFeed feed) : MemoryStream(Installer, writable: false)
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (Position > 0)
                {
                    feed.Waiting = true;
                    try { await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, cancellationToken); }
                    catch (OperationCanceledException) { feed.Cancelled = true; throw; }
                }
                return await base.ReadAsync(buffer[..Math.Min(buffer.Length, 8192)], cancellationToken);
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Get || request.Headers.Authorization != null ||
                request.Headers.Contains("Cookie") || request.Headers.Contains("X-Emby-Token"))
                throw new TestFailure("Expected an anonymous request to the LovisPlayer release feed.");
            switch (request.RequestUri?.AbsoluteUri)
            {
                case Download + Sums:
                    Interlocked.Increment(ref _manifests);
                    return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Manifest) };
                case Download + Setup:
                    return new(HttpStatusCode.OK)
                    {
                        Content = Interlocked.Increment(ref _installers) == 1
                            ? new StreamContent(new SlowInstaller(this)) : new ByteArrayContent(Installer)
                    };
                case "https://api.github.com/repos/ByLovis/LovisPlayer/releases/latest":
                    break;
                default:
                    throw new TestFailure("Unexpected release or asset URL.");
            }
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
                    prerelease = false,
                    assets = new[] { Asset(Setup, Installer), Asset(Sums, Manifest) }
                })
            };
        }
    }

    private static bool UpdateAction(MainWindow shell, string name) =>
        FindButtons(shell.Page, name).Any(b => b.IsVisible);

    private static async Task VerifyUpdateSettingsAsync(MainWindow shell, string path, UpdateFeed feed)
    {
        await ClickAsync(shell, "关于");
        if (!Text(shell.Page, "© 2026 ByLovis  ·  GPL-3.0-or-later") ||
            !FindButtons(shell.Page, "查看源代码").Any(b => b.IsVisible))
            throw new TestFailure("About is missing the project license or source link.");
        CheckBox Automatic() => Descendants<CheckBox>(shell.Page).Single(c => AutomationProperties.GetName(c) == "启动时检查更新");
        Button CheckButton() => Descendants<Button>(shell.Page).Single(b => AutomationProperties.GetName(b) == "检查更新");
        bool ReleaseLink() => UpdateAction(shell, "查看发布页");
        bool Download() => UpdateAction(shell, "下载更新");
        if (Automatic().IsChecked != false || new SettingsStore(path).Value.AutoCheckUpdates ||
            feed.Requests != 0 || ReleaseLink() || Download())
            throw new TestFailure("Update checks must be opt-in, including when opening About.");

        Fire(CheckButton());
        await Until(() => feed.Requests > 0);
        // Simulate a second activation queued before the disabled state reached the screen.
        Fire(CheckButton());
        if (CheckButton().IsEnabled || !CheckButton().IsVisible || feed.Requests != 1)
            throw new TestFailure("The manual check stayed interactive or sent duplicate requests.");
        feed.ReleaseFirst.SetResult();
        await Until(() => Text(shell.Page, "未找到公开的正式版") && CheckButton().IsEnabled);
        if (ReleaseLink() || Download()) throw new TestFailure("A missing release exposed an update action.");

        await ClickAsync(shell, "检查更新");
        await Until(() => Text(shell.Page, "9.9.9") && ReleaseLink() && Download() && CheckButton().IsEnabled);
        if (feed.Requests != 2 || Text(shell.Page, "未找到公开的正式版"))
            throw new TestFailure("Retrying a failed release query kept stale status.");
        Automatic().IsChecked = true;
        await Idle(shell);
        if (!new SettingsStore(path).Value.AutoCheckUpdates || feed.Requests != 2 || feed.Manifests != 0 || feed.Installers != 0)
            throw new TestFailure("Opting into startup checks did not persist or started a query or download.");
        await CaptureAsync(shell, "settings-updates");

        await ClickAsync(shell, "下载更新");
        await Until(() => feed.Waiting && UpdateAction(shell, "取消下载"),
            () => "The first partial setup download did not expose a cancel action.");
        if (Download() || feed.Manifests != 1 || feed.Installers != 1)
            throw new TestFailure("An in-flight download allowed duplicate activation or skipped verification.");
        await ClickAsync(shell, "取消下载");
        await Until(() => feed.Cancelled && Download() && CheckButton().IsEnabled && !UpdateAction(shell, "取消下载"),
            () => "Cancelling the partial download did not interrupt the stream and restore update actions.");
        Console.WriteLine("PASS  About, opt-in updates, missing release, retry, version link and in-flight download cancellation.");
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
                    if (!Text(shell.Page, "9.9.9") || !UpdateAction(shell, "查看发布页") || !UpdateAction(shell, "下载更新"))
                        throw new TestFailure("The persisted release disappeared on the next launch.");
                    await Task.Delay(3000);
                    if (feed.Requests != before || app.Settings.LastUpdateCheckUtc != last || feed.Installers != 1 || feed.Manifests != 1)
                        throw new TestFailure("A recent startup check did not suppress a second request.");

                    // Only the version survived the previous window. Clicking download
                    // must refresh the release metadata and retry both verified assets.
                    await ClickAsync(shell, "下载更新");
                    await Until(() => UpdateAction(shell, "重启并更新") || UpdateAction(shell, "安装新版"),
                        () => "A verified download did not offer installation.");
                    if (feed.Requests != before + 1 || feed.Manifests != 2 || feed.Installers != 2 || UpdateAction(shell, "取消下载"))
                        throw new TestFailure("The saved version did not trigger one metadata refresh and one verified download.");
                    await CaptureAsync(shell, "settings-update-ready");
                    await ClickAsync(shell, "删除更新包");
                    await Until(() => UpdateAction(shell, "检查更新") && UpdateAction(shell, "下载更新"));
                    if (Directory.EnumerateFiles(Path.Combine(path, "updates")).Any())
                        throw new TestFailure("Discard left the pending installer on disk.");
                }
                else
                {
                    await Until(() => feed.Requests > before && app.Settings.LastUpdateCheckUtc > last);
                    if (feed.Requests != before + 1 || feed.Manifests != 2 || feed.Installers != 2 ||
                        new SettingsStore(path).Value.LastUpdateCheckUtc != app.Settings.LastUpdateCheckUtc)
                        throw new TestFailure("The due startup check did not persist a new timestamp exactly once.");
                }
            }
            finally { shell.Close(); }
        }
        Console.WriteLine("PASS  Daily checks at 23h and 25h, cached release metadata refresh and verified download to install prompt.");
    }
}
