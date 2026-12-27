using System.Net;
using System.Net.Http.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

internal static partial class Program
{
    private sealed class WatchGate(bool reject = false)
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Reject => reject;
        public Task Entered => _entered.Task.WaitAsync(Timeout);
        public void Release() => _release.TrySetResult();
        public Task Pause(CancellationToken ct)
        {
            _entered.TrySetResult();
            return _release.Task.WaitAsync(Timeout, ct);
        }
    }

    private sealed class WatchLibrary(HttpMessageInvoker secondary) : DelegatingHandler(new LibraryHandler())
    {
        public WatchGate? Save, Resume;
        public int Writes, Resumes, Details;
        private volatile bool _watched;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "other.invalid") return await secondary.SendAsync(request, ct);
            if (uri.AbsolutePath.EndsWith("/PlayedItems/Season-1", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref Writes);
                if (Interlocked.Exchange(ref Save, null) is { } save)
                {
                    await save.Pause(ct);
                    if (save.Reject) return new HttpResponseMessage(HttpStatusCode.Forbidden);
                }
                var result = await base.SendAsync(request, ct);
                if (result.IsSuccessStatusCode) _watched = request.Method == HttpMethod.Post;
                return result;
            }
            if (uri.AbsolutePath.EndsWith("/Items/Resume", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref Resumes);
                // Freeze the response before waiting, like a stale in-flight request.
                var snapshot = _watched ? new HttpResponseMessage(HttpStatusCode.OK)
                { Content = JsonContent.Create(new ItemPage()) } : await base.SendAsync(request, ct);
                if (Interlocked.Exchange(ref Resume, null) is { } resume) await resume.Pause(ct);
                return snapshot;
            }
            if (uri.AbsolutePath.EndsWith("/Items/Series-1", StringComparison.Ordinal)) Interlocked.Increment(ref Details);
            return await base.SendAsync(request, ct);
        }
    }

    private static async Task WatchRacesAsync()
    {
        var root = Directory.CreateTempSubdirectory("LovisPlayer-watch-");
        try
        {
            using var secondary = new HttpMessageInvoker(new LibraryHandler());
            var handler = new WatchLibrary(secondary);
            using var services = new PlayerServices(root.FullName, new HttpClient(handler));
            var source = LibraryHandler.CreateSource();
            var other = new LibrarySource
            {
                Kind = SourceKind.Emby,
                Address = "https://other.invalid/emby/",
                Name = "第二媒体库",
                UserName = "测试二",
                UserId = source.UserId,
                ServerId = source.ServerId,
                Secret = "fixture"
            };
            services.Settings.Sources.AddRange([source, other]);
            services.Settings.Player.Mute = true;
            services.Settings.ReportProgress = false;
            services.Select(source);
            var shell = new MainWindow(services) { Width = 1290, Height = 838 };
            OffscreenSheets.HideFromDesktop(shell);
            try
            {
                shell.Show();
                await Idle(shell);
                await CheckWatchRacesAsync(shell, handler, services);
                if (shell.IsActive || !OffscreenSheets.Hidden(shell)) throw new TestFailure("Watch test left the background.");
                Console.WriteLine("PASS  Season edits across cached and loading lists, account isolation and reconnect.");
            }
            finally { shell.Close(); }
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task CheckWatchRacesAsync(MainWindow shell, WatchLibrary handler, PlayerServices services)
    {
        Button Command(bool played) => Descendants<Button>(shell.Page).Single(b =>
            AutomationProperties.GetName(b) == (played ? "整季标记为已观看" : "整季标记为未观看"));
        Task OpenSeries() => InvokeAsync(shell, FindButtons(shell.Page, "星环观测站")
            .Single(b => AutomationProperties.GetHelpText(b).Contains("查看详情")));
        async Task SwitchAccount()
        {
            await ClickAsync(shell, "媒体源");
            await ClickAsync(shell, "切换");
            await OpenSeries();
        }
        void CheckSeason(bool played, bool saving)
        {
            var cards = EpisodeShelfTests.CompactCards(shell.Page.Episodes!.Value.Shelf);
            if (cards.Length == 0 || cards.Any(b => AutomationProperties.GetItemStatus(b) != (played ? "已观看" : "未观看")) ||
                Command(played).IsEnabled || Command(!played).IsEnabled == saving)
                throw new TestFailure($"Wrong season badges or commands. Watched={played}, saving={saving}.");
        }

        var home = shell.Page;
        Require(shell, "继续观看");
        await OpenSeries();
        var series = shell.Page;
        var mark = handler.Save = new WatchGate();
        Fire(Command(true));
        await mark.Entered;
        await InvokeAsync(shell, shell.BackButton);
        if (shell.Page != home || handler.Resumes != 1) throw new TestFailure("Back rebuilt a valid cached home.");
        mark.Release();
        await Until(() => handler.Resumes >= 2 && shell.Busy.Visibility == Visibility.Collapsed);
        await Idle(shell);
        if (handler.Resumes != 2 || Text(shell.Page, "继续观看"))
            throw new TestFailure("A late save failed to update the restored home exactly once.");
        await InvokeAsync(shell, shell.NextButton);
        if (shell.Page != series || handler.Details != 1) throw new TestFailure("The cached detail was needlessly reloaded.");
        CheckSeason(true, false);

        var clear = handler.Save = new WatchGate();
        Fire(Command(false));
        await clear.Entered;
        var snapshot = handler.Resume = new WatchGate();
        Fire(FindButtons(shell, "首页").First());
        await snapshot.Entered;
        clear.Release();
        await Until(() => shell.Page.ProgressOutdated, () => "Loading home missed a committed edit.");
        snapshot.Release();
        await Until(() => handler.Resumes >= 4 && shell.Busy.Visibility == Visibility.Collapsed);
        await Idle(shell);
        Require(shell, "继续观看");
        if (handler.Resumes != 4) throw new TestFailure("A stale home response caused repeated refreshes.");
        await InvokeAsync(shell, shell.BackButton);
        CheckSeason(false, false);

        var original = services.Emby!;
        var pending = handler.Save = new WatchGate();
        Fire(Command(true));
        await pending.Entered;
        await SwitchAccount();
        if (services.Emby?.Server == original.Server) throw new TestFailure("Account did not switch.");
        CheckSeason(false, false);
        await SwitchAccount();
        if (services.Emby == original || services.Emby?.Server != original.Server)
            throw new TestFailure("Reconnection did not create a new client for the same source.");
        CheckSeason(true, true);
        Fire(Command(false));
        var reconnected = shell.Page;
        pending.Release();
        await Until(() => Command(false).IsEnabled, () => "Reconnected account did not receive a committed edit.");
        await Idle(shell);
        CheckSeason(true, false);
        if (shell.Page != reconnected || handler.Writes != 3 || handler.Details != 2)
            throw new TestFailure("Reconnection duplicated a write or replaced a correctly updated detail.");

        var rejected = handler.Save = new WatchGate(reject: true);
        Fire(Command(false));
        await rejected.Entered;
        await ClickAsync(shell, "媒体源");
        await ClickAsync(shell, "打开");
        await OpenSeries();
        CheckSeason(false, true);
        rejected.Release();
        await Until(() => Command(false).IsEnabled, () => "Reconnection lost the rollback after a rejected write.");
        CheckSeason(true, false);

        var watch = Command(true);
        var reset = handler.Save = new WatchGate();
        Fire(Command(false));
        await reset.Entered;
        await ClickAsync(shell, "电影");
        Require(shell, "潮汐以外");
        var movies = shell.Page;
        reset.Release();
        await Until(() => watch.IsEnabled, () => "The cached series did not receive the reset.");
        await Idle(shell);
        if (shell.Page != movies || movies.ProgressOutdated || handler.Writes != 5)
            throw new TestFailure("An unrelated movie gallery was invalidated by an episode edit.");
    }
}
