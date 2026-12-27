using System.Net;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

/// <summary>Exercise real playback controls against an in-memory danmu_api service, with no external connections.</summary>
internal sealed partial class DanmuPlayerFixture : HttpMessageHandler
{
    internal const string Address = "https://danmu.invalid/fixture";
    private const string Legacy = "https://legacy.invalid/{id}";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(8);
    private readonly TaskCompletionSource _retryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _retryCanceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _awaitingSwitch = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _switched = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _firstSearch = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _obsoleteResults = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _obsoleteDelivered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _matches, _searches, _autoLoads;

    internal static async Task CheckQueriesAsync(PlayerServices app, string path)
    {
        await using var local = new MediaSession(app, PlayItem.Direct(path));
        Verify(local.CommentQuery(false) == null && local.CommentQuery(true)?.MatchName == "第一项",
            "Local matching did not respect file-name consent.");
        await using var web = new MediaSession(app, PlayItem.Direct("https://media.invalid/hidden/movie.mp4?token=hidden"));
        Verify(web.CommentQuery(true) == null, "Direct links must not be used even with file-name matching.");
        await using var playlist = new MediaSession(app, new PlayItem("secret metadata", path, new LibrarySource { Kind = SourceKind.Playlist }));
        Verify(playlist.CommentQuery(true)?.MatchName == "第一项", "A playlist label replaced the actual file name.");
        foreach (string value in new[] { @"D:\Private Folder", @"D:\Movies\token_private.mkv",
            "custom://server/opaque/movie.mp4", "https://name:secret@media.invalid/movie.mp4", @"\\server\library\movie.mp4?token=guest" })
        {
            await using var media = new MediaSession(app, new PlayItem("unsafe", value));
            Verify(media.CommentQuery(true) == null, "A URL, token or folder was eligible for matching.");
        }
        foreach (string suffix in new[] { ".xml.", ".JSON ", ".xml::$DATA", ".json:extra.srt" })
        {
            try
            {
                await OpenRequest.ParseAsync([path + suffix], default);
                throw new InvalidOperationException("Local metadata was accepted as media.");
            }
            catch (ArgumentException) { }
        }
        var server = new LibrarySource { Kind = SourceKind.Emby };
        var episode = new MediaItem { Id = "id", Type = "Episode", SeriesName = "剧名", ParentIndexNumber = 2, IndexNumber = 3 };
        await using var emby = new MediaSession(app, PlayItem.FromEmby(server, episode));
        Verify(emby.CommentQuery(false)?.MatchName == "剧名 S02E03", "Emby matching should use metadata.");
        var settings = new DanmakuOptions { ApiAddress = Address, UrlTemplate = Legacy };
        var original = PlayerWindow.CommentSource(emby, settings);
        var file = PlayerWindow.CommentSource(local, settings);
        settings.AllowFileNames = true;
        settings.UrlTemplate = "https://new.invalid/{id}";
        Verify(PlayerWindow.CommentSource(emby, settings) == original && PlayerWindow.CommentSource(local, settings) != file,
            "A file-name toggle or dormant template displaced an active Emby selection.");
        settings.ApiAddresses = [Address, "https://other.invalid/key"];
        Verify(PlayerWindow.CommentSource(emby, settings) != original, "An additional service did not invalidate the track.");
        settings.ApiAddresses = [];
        settings.UseUrlTemplate = false;
        Verify(PlayerWindow.CommentSource(emby, settings) == ("", "", false), "A disabled template became active.");
        settings.UseUrlTemplate = true;
        Verify(PlayerWindow.CommentSource(emby, settings).Template == settings.UrlTemplate &&
            PlayerWindow.CommentSource(local, settings) == ("", "", false), "Compatibility source scope changed.");
    }

    internal async Task RequestBeforeSwitchAsync(PlayerOverlay ui)
    {
        Click(Find<Button>(ui.DrawerItems, "重新匹配")!);
        await _awaitingSwitch.Task.WaitAsync(Deadline);
    }

    internal async Task VerifySwitchAsync()
    {
        await _switched.Task.WaitAsync(Deadline);
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Verify(_matches == 3 && _autoLoads == 1, "A delayed match fetched another track after a queue switch.");
    }

    private static async Task CheckTemplatePrivacyAsync(PlayerOverlay owner, Func<Func<bool>, string, Task> until)
    {
        var options = new DanmakuOptions { ApiAddress = Address, UrlTemplate = Legacy };
        for (int pass = 0; pass < 3; pass++)
        {
            var sheet = DanmuSettingsDialog.Create(owner, options, () => { });
            var work = owner.Dispatcher.InvokeAsync(sheet.ShowDialog).Task;
            try
            {
                await until(() => sheet.IsVisible, "Missing template consent dialog.");
                var address = Find<TextBox>(sheet.Body, "danmu_api 服务地址")!;
                var use = Find<CheckBox>(sheet.Body, "启用 Emby 兼容接口")!;
                if (pass == 0)
                {
                    Verify(!use.IsVisible, "A dormant fallback was active with danmu_api.");
                    address.Clear();
                }
                Verify(use.IsVisible && use.IsChecked == (pass == 2), "Fallback consent was implicit or lost.");
                if (pass == 1) use.IsChecked = true;
                Click(Find<Button>(sheet, "保存")!);
                await work.WaitAsync(Deadline);
                Verify(options.ApiAddress.Length == 0 && options.UrlTemplate == Legacy && options.UseUrlTemplate == (pass != 0),
                    "Clearing the API must leave a saved but inactive template until explicitly enabled.");
            }
            finally
            {
                if (sheet.IsVisible) sheet.Close();
                await work.WaitAsync(Deadline);
            }
        }
    }

    private async Task CheckSeasonPickerAsync(PlayerOverlay owner, Func<Func<bool>, string, Task> until)
    {
        using var client = new HttpClient(this, disposeHandler: false);
        var target = DanmuQuery.FromFileTitle("老友记S08E05.mkv")!;
        var picker = new DanmuPicker(owner, new DanmuSources(client, [Address]), target.Title, target, default);
        var work = owner.Dispatcher.InvokeAsync(picker.ShowDialog).Task;
        try
        {
            await until(() => owner.OwnedWindows.OfType<Sheet>().Any(s => s.IsVisible), "No seasonal search dialog.");
            var sheet = owner.OwnedWindows.OfType<Sheet>().Single(s => s.IsVisible);
            Verify(Find<TextBox>(sheet.Body, "片名或剧名")?.Text == "老友记", "A release tag reached the search field.");
            Click(Find<Button>(sheet.Body, "搜索")!);
            Button? Season() => Find<Button>(sheet.Body, "老友记 第八季(2001)【电视剧】from tencent");
            await until(() => Season()?.IsEnabled == true, "The expected season remained on a later page.");
            Verify(AutomationProperties.GetHelpText(Season()!) == "匹配当前季集", "Target season was not highlighted.");
            Click(Season()!);
            Button? Episode() => Find<Button>(sheet.Body, Format.Join("【qq】 老友记 第 八季 第5集", "第 5 集"));
            await until(() => Episode()?.IsEnabled == true, "The title-only episode was not brought into view.");
            Verify(AutomationProperties.GetHelpText(Episode()!) == "匹配当前季集", "Wrong episode highlight.");
        }
        finally
        {
            foreach (var sheet in owner.OwnedWindows.OfType<Sheet>().Where(w => w.IsVisible).ToList()) sheet.Close();
            await work.WaitAsync(Deadline);
        }
    }

    private async Task ExerciseSettingsAsync(PlayerOverlay ui, Func<Func<bool>, string, Task> until)
    {
        var open = Find<Button>(ui.DrawerItems, "danmu_api 与屏蔽词")!;
        var work = ui.Dispatcher.InvokeAsync(() => Click(open)).Task;
        try
        {
            await until(() => ui.OwnedWindows.OfType<Sheet>().Any(s => s.IsVisible), "No service configuration.");
            var sheet = ui.OwnedWindows.OfType<Sheet>().Single(s => s.IsVisible);
            var root = Find<TextBox>(sheet.Body, "danmu_api 服务地址")!;
            var allow = Find<CheckBox>(sheet.Body, "允许用本地和网盘文件名匹配");
            var save = Find<Button>(sheet, "保存")!;
            Verify(OffscreenSheets.Hidden(sheet) && root.IsVisible && !root.IsReadOnly && root.Text == Address && allow?.IsChecked == true,
                "Saved service or explicit file-name consent missing.");
            root.Text = "file:///C:/ignored.xml";
            Click(save);
            Verify(sheet.IsVisible && save.IsEnabled && ui.Danmaku.Count == 1, "Local address accepted or current comments lost.");
            root.Text = Address;
            Click(Find<Button>(sheet.Body, "兼容接口设置")!);
            Find<PasswordBox>(sheet.Body, "Emby 兼容接口模板")!.Password = Legacy;
            Find<TextBox>(sheet.Body, "屏蔽词")!.Text = "离线屏蔽词";
            Click(save);
            await work.WaitAsync(Deadline);
            Verify(_matches == 2 && ui.Danmaku.Count == 1 && VisualTreeHelper.GetChildrenCount(ui.Danmaku) == 1,
                "Editing filter words refetched or discarded active comments.");
        }
        finally
        {
            foreach (var sheet in ui.OwnedWindows.OfType<Sheet>().Where(w => w.IsVisible).ToList()) sheet.Close();
            await work.WaitAsync(Deadline);
        }
    }

    internal async Task ExerciseAsync(PlayerOverlay ui, CheckBox toggle, Func<Func<bool>, string, Task> until)
    {
        Verify(_matches == 1, "D did not request exactly one match.");
        Slider Setting(string label) => ui.DrawerItems.Children.OfType<Slider>().Single(c => AutomationProperties.GetName(c) == label);
        var position = Setting("垂直位置");
        var visual = (Visual)VisualTreeHelper.GetChild(ui.Danmaku, 0);
        double top = VisualTreeHelper.GetOffset(visual).Y;
        position.Value = 50;
        double middle = VisualTreeHelper.GetOffset(visual).Y;
        position.Value = 100;
        double bottom = VisualTreeHelper.GetOffset(visual).Y;
        Verify(top >= 0 && middle > top + 40 && bottom > middle + 40 &&
               Math.Abs(middle - (top + bottom) / 2) <= 1 && bottom < ui.Danmaku.ActualHeight &&
               ReferenceEquals(visual, VisualTreeHelper.GetChild(ui.Danmaku, 0)), "Position did not update paused comments in place.");
        position.Value = 50;
        var delay = Setting("弹幕延迟");
        delay.Value = 1;
        Verify(VisualTreeHelper.GetChildrenCount(ui.Danmaku) == 0, "Positive delay did not hide a comment before its start.");
        delay.Value = 0;
        Verify(VisualTreeHelper.GetChildrenCount(ui.Danmaku) == 1, "Resetting the delay did not restore paused comments.");

        if (UIElementAutomationPeer.CreatePeerForElement(toggle)?.GetPattern(PatternInterface.Toggle) is not IToggleProvider control)
            throw new InvalidOperationException("Missing accessible comments toggle.");
        control.Toggle();
        Verify(toggle.IsChecked == false && VisualTreeHelper.GetChildrenCount(ui.Danmaku) == 0, "Click did not hide comments.");
        control.Toggle();
        Verify(toggle.IsChecked == true && VisualTreeHelper.GetChildrenCount(ui.Danmaku) == 1 && _matches == 1,
            "Click did not reuse existing comments.");

        var retry = Find<Button>(ui.DrawerItems, "重新匹配")!;
        Click(retry);
        await _retryStarted.Task.WaitAsync(Deadline);
        Click(Find<Button>(ui.DrawerItems, "停止匹配")!);
        await _retryCanceled.Task.WaitAsync(Deadline);
        Verify(ui.Danmaku.Count == 1, "Canceling a rematch lost the active track.");

        using var offscreen = new OffscreenSheets();
        await CheckTemplatePrivacyAsync(ui, until);
        await CheckSeasonPickerAsync(ui, until);
        await CheckSourcePickerAsync(ui, until);
        await ExerciseSettingsAsync(ui, until);
        var automatic = Find<CheckBox>(ui.DrawerItems, "自动匹配")!;
        automatic.IsChecked = false;
        automatic.IsChecked = true;
        Verify(_matches == 2 && ui.Danmaku.Count == 1, "Enabling auto match replaced an active selection.");
        var search = Find<Button>(ui.DrawerItems, "搜索弹幕")!;
        var work = ui.Dispatcher.InvokeAsync(() => Click(search)).Task;
        try
        {
            await until(() => ui.OwnedWindows.OfType<Sheet>().Any(s => s.IsVisible), "No search dialog.");
            var sheet = ui.OwnedWindows.OfType<Sheet>().Single(s => s.IsVisible);
            Verify(OffscreenSheets.Hidden(sheet) && _searches == 0, "Opening the search dialog sent a query.");
            var name = Find<TextBox>(sheet.Body, "片名或剧名")!;
            Verify(name.Text == "第一项", "Search field was not prefilled from the permitted title.");
            var submit = Find<Button>(sheet.Body, "搜索")!;
            name.Text = "网络错误";
            Click(submit);
            TextBlock Status() => sheet.Body.Children.OfType<DockPanel>().SelectMany(p => p.Children.OfType<TextBlock>()).Single();
            await until(() => Status().Text.Contains("无法连接"), "Network error feedback was missing.");
            Verify(!Status().Text.Contains("fixture") && !Status().Text.Contains("sensitive-path") && ui.Danmaku.Count == 1,
                "Error exposed credentials or lost the original track.");
            name.Text = "旧搜索";
            Click(submit);
            await _firstSearch.Task.WaitAsync(Deadline);
            name.Text = "测试剧";
            Click(submit);
            await until(() => Find<Button>(sheet.Body, "测试剧")?.IsEnabled == true, "No search results.");
            _obsoleteResults.TrySetResult();
            await _obsoleteDelivered.Task.WaitAsync(Deadline);
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Verify(Find<Button>(sheet.Body, "旧结果") == null && Find<Button>(sheet.Body, "测试剧")?.IsEnabled == true,
                "A delayed search replaced the latest results.");
            Click(Find<Button>(sheet.Body, "测试剧")!);
            await until(() => Find<Button>(sheet.Body, "特别篇")?.IsEnabled == true, "No episodes.");
            Click(Find<Button>(sheet.Body, "特别篇")!);
            await work.WaitAsync(Deadline);
            Verify(_searches == 1 && !ui.Drawer.IsVisible && ui.Danmaku.Count == 2 &&
                VisualTreeHelper.GetChildrenCount(ui.Danmaku) == 2, "Manual selection failed to replace the track.");
            Click(ui.Comments);
        }
        finally
        {
            foreach (var sheet in ui.OwnedWindows.OfType<Sheet>().Where(w => w.IsVisible).ToList()) sheet.Close();
            await work.WaitAsync(Deadline);
        }
        Console.WriteLine("PASS  danmu_api settings, match, position, delay, toggle, cancellation, search and episode selection.");
    }

    private static T? Find<T>(DependencyObject root, string label) where T : FrameworkElement
    {
        if (root is T result && AutomationProperties.GetName(result) == label) return result;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            if (Find<T>(child, label) is { } match) return match;
        return null;
    }

    private static void Verify(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        Verify(uri.AbsoluteUri.StartsWith(Address + "/api/v2/", StringComparison.Ordinal), "Invalid service prefix.");
        switch (uri.AbsolutePath)
        {
            case "/fixture/api/v2/match":
                using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
                    Verify(body.RootElement.GetProperty("fileName").GetString() == "第一项", "Match sent something other than the title.");
                int requestNumber = Interlocked.Increment(ref _matches);
                if (requestNumber == 3)
                {
                    _awaitingSwitch.TrySetResult();
                    // Simulate a server finishing the previous item's match during a rapid video switch.
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { _switched.TrySetResult(); }
                }
                if (requestNumber == 2)
                {
                    _retryStarted.TrySetResult();
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                    finally { if (ct.IsCancellationRequested) _retryCanceled.TrySetResult(); }
                }
                return Json("""{"success":true,"isMatched":true,"matches":[{"episodeId":1,"animeTitle":"测试影片"}]}""");
            case "/fixture/api/v2/comment/1":
                Interlocked.Increment(ref _autoLoads);
                return Json("""{"comments":[{"p":"0,5,16777215,u","m":"暂停时显示弹幕"}]}""");
            case "/fixture/api/v2/bangumi/108":
                return Json(JsonSerializer.Serialize(new
                {
                    bangumi = new
                    {
                        episodes = Enumerable.Range(1, 8).Select(n =>
                    new { episodeId = n, episodeTitle = n == 8 ? "【qq】 老友记 第 八季 第5集" : $"第{n + 10}集" })
                    }
                }));
            case "/fixture/api/v2/search/anime":
                if (uri.Query == "?keyword=" + Uri.EscapeDataString("老友记"))
                    return Json(JsonSerializer.Serialize(new
                    {
                        animes = Enumerable.Range(1, 8).Select(n => new
                        {
                            animeId = 100 + n,
                            animeTitle = n == 8 ? "老友记 第八季(2001)【电视剧】from tencent" : $"老友记 第{n}季"
                        })
                    }));
                if (uri.Query == "?keyword=" + Uri.EscapeDataString("旧搜索"))
                {
                    _firstSearch.TrySetResult();
                    await _obsoleteResults.Task.WaitAsync(Deadline); // Deliberately complete after cancellation.
                    if (ct.IsCancellationRequested) _obsoleteDelivered.TrySetResult();
                    return Json("""{"animes":[{"animeId":44,"animeTitle":"旧结果"}]}""");
                }
                if (uri.Query == "?keyword=" + Uri.EscapeDataString("网络错误"))
                    throw new HttpRequestException(Address + "/sensitive-path");
                Verify(uri.Query == "?keyword=" + Uri.EscapeDataString("测试剧"), "Wrong search parameter.");
                Interlocked.Increment(ref _searches);
                return Json("""{"animes":[{"animeId":20,"animeTitle":"测试剧"}]}""");
            case "/fixture/api/v2/bangumi/20":
                return Json("""{"bangumi":{"episodes":[{"episodeId":99,"episodeTitle":"特别篇"}]}}""");
            case "/fixture/api/v2/comment/99":
                return Json("""{"comments":[{"p":"0,5,255,u","m":"手动选择"},{"p":"0,4,16777215,u","m":"底部"}]}""");
            default:
                throw new InvalidOperationException("Unexpected danmu_api request.");
        }
    }

    private static HttpResponseMessage Json(string data) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(data, Encoding.UTF8, "application/json")
    };
}
