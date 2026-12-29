using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Desktop.Services;
using LovisPlayer.Playback;

using static LovisPlayer.UiTests.OffscreenSheets;

namespace LovisPlayer.UiTests;

/// <summary>Real modal forms against an in-memory server. Both accounts intentionally share an origin.</summary>
internal static class AccountFlowTests
{
    private const string Origin = "https://cinema.invalid/site/emby/";
    private const string ServerName = "离线影院";
    private const string Wrong = "OnlyInPw-wrong";
    private const string Pending = "OnlyInPw-cancel";
    private const string NewPassword = "  OnlyInPw-更新 + & =  ";
    private const string NewToken = "fixture-token-renewed";
    private static readonly Account First = new("alpha", "user-a", "  OnlyInPw 雪\"&+\\%#?!  ", "fixture-token-a");
    private static readonly Account Second = new("beta", "user-b", "OnlyInPw 🐳* + %=", "fixture-token-b");
    private sealed record Account(string Name, string Id, string Password, string Token);

    internal static async Task RunAsync()
    {
        using var sheets = new OffscreenSheets();
        var profile = Directory.CreateTempSubdirectory("LovisPlayer-account-");
        using var server = new Server();
        try
        {
            string folder = profile.FullName;
            string firstKey = "", secondKey = "";
            await WithWindowAsync(folder, server, async (shell, services) =>
            {
                Click(Find(shell.MainNav, "媒体源"));
                await ReadyAsync(shell);
                await Program.CaptureAsync(shell, "sources");
                await DialogAsync(shell, Find(shell.Page, "连接飞牛影视"), "连接飞牛影视", async form =>
                {
                    await Program.CaptureAsync(form, "fntv-login");
                    Fill(form, First, Wrong);
                    Click(Find(form, "登录"));
                    await UntilAsync(() => Find(form, "登录").IsEnabled && Text(form, "请输入局域网 IPv4 地址"),
                        "FnTV accepted a non-LAN address.");
                    Check(server.Rejected == 0 && services.Settings.Sources.Count == 0, "Invalid FnTV login reached the server.");
                    form.Close();
                });
                var probe = new Sheet(shell, "Preflight");
                try
                {
                    Check(Hidden(probe) && new WindowInteropHelper(probe).Handle == 0,
                        "Sheet would not be hidden before the first show.");
                }
                finally { probe.Close(); }

                await DialogAsync(shell, Find(shell.Page, "连接 Emby"), "连接 Emby", async form =>
                {
                    var password = Fill(form, First, Wrong);
                    Click(Find(form, "登录"));
                    await UntilAsync(() => Find(form, "登录").IsEnabled && Text(form, "未接受账号或密码"),
                        "Failed login did not restore the form.");
                    Check(!Text(form, "private-response") && services.Settings.Sources.Count == 0 &&
                        services.Emby == null && server.Rejected == 1, "Failed login leaked an error or added an account.");
                    password.Password = First.Password;
                    Click(Find(form, "登录"));
                });
                var first = Saved(folder, First, First);
                firstKey = first.Key;
                Check(services.Emby?.Server.Key == first.Key && server.Views.Contains(First.Id),
                    "The corrected login did not load the account.");

                await SwitchAsync(shell, null);
                Check(services.Emby == null && new SettingsStore(folder).Value.ActiveSourceId == null &&
                    server.Logouts.IsEmpty, "Local mode logged out or forgot an account.");
                await DialogAsync(shell, Find(shell.Page, "连接 Emby"), "连接 Emby", form =>
                {
                    Fill(form, Second, Second.Password);
                    Click(Find(form, "登录"));
                    return Task.CompletedTask;
                });
                var second = Saved(folder, Second, First, Second);
                secondKey = second.Key;
                Check(first.Key != second.Key && first.DeviceId != second.DeviceId, "Account identity collision.");

                Click(Find(shell.MainNav, "媒体源"));
                await ReadyAsync(shell);
                await DialogAsync(shell, AccountButton(shell, First, "重新登录"), "重新登录", async form =>
                {
                    Fill(form, First, Pending, true);
                    Click(Find(form, "登录"));
                    await server.Started.Task.WaitAsync(TimeSpan.FromSeconds(6));
                    Check(!Find(form, "登录").IsEnabled, "An in-flight login allowed duplicate submission.");
                    Click(Find(form, "取消"));
                    await server.Canceled.Task.WaitAsync(TimeSpan.FromSeconds(6));
                });
                Check(Saved(folder, Second, First, Second).Key == secondKey && services.Emby?.Server.Key == secondKey &&
                    services.Settings.Sources.Single(s => s.Key == firstKey).Secret == First.Token && server.Logouts.IsEmpty,
                    "Canceling a login changed another account or its session.");
            });

            int attempts = server.Authentications, views = server.Views.Count;
            await WithWindowAsync(folder, server, async (shell, services) =>
            {
                Check(services.Emby?.Server.Key == secondKey && server.Authentications == attempts &&
                    server.Views.Count > views && server.Views.Last() == Second.Id, "Reopening did not use the saved token.");
                await SwitchAsync(shell, First);
                Check(Saved(folder, First, First, Second).Key == firstKey && server.Views.Last() == First.Id &&
                    server.Authentications == attempts && server.Logouts.IsEmpty, "Switching the account lost a session.");

                Click(Find(shell.MainNav, "媒体源"));
                await ReadyAsync(shell);
                await DialogAsync(shell, AccountButton(shell, Second, "重新登录"), "重新登录", form =>
                {
                    Fill(form, Second, NewPassword, true);
                    Click(Find(form, "登录"));
                    return Task.CompletedTask;
                });
                var renewed = Second with { Token = NewToken };
                Check(Saved(folder, renewed, First, renewed).Key == secondKey && server.Views.Last() == Second.Id,
                    "Reauthentication failed to update the existing source.");
                Click(Find(shell.MainNav, "媒体源"));
                await ReadyAsync(shell);
                await RemoveAsync(shell, First, confirm: false);
                Check(server.Logouts.IsEmpty && Saved(folder, renewed, First, renewed).Key == secondKey,
                    "Canceled removal changed saved accounts.");
                await RemoveAsync(shell, First, confirm: true);
                await UntilAsync(() => server.Logouts.Count == 1, "Missing targeted logout.");
                Check(server.Logouts.Single() == First.Id && services.Emby?.Server.Key == secondKey &&
                    Saved(folder, renewed, renewed).Key == secondKey, "Removing the inactive account affected its peer.");
                await RemoveAsync(shell, Second, confirm: true);
                await UntilAsync(() => server.Logouts.Count == 2, "Missing final logout.");
                var empty = new SettingsStore(folder).Value;
                Check(empty.Sources.Count == 0 && empty.ActiveSourceId == null && services.Emby == null &&
                    server.Logouts.Last() == Second.Id && server.Authentications == 5 && !server.Invalid,
                    "Final account removal or request isolation failed.");

                await DialogAsync(shell, Find(shell.Page, "连接飞牛影视"), "连接飞牛影视", form =>
                {
                    Fill(form, First, First.Password);
                    Children<TextBox>(form.Body).Single(f => AutomationProperties.GetName(f) == "服务器地址")
                        .Text = "http://192.168.1.2:80";
                    Click(Find(form, "登录"));
                    return Task.CompletedTask;
                });
                Check(services.Emby?.Server.IsFnTv == true, "FnTV login did not select the account.");
            });
            var paused = new PlaybackSnapshot { Loaded = true, Started = true, Paused = true, Seekable = true,
                Duration = 120, Position = 51, RestartCount = 1 };
            void Rewind(MediaSession session)
            {
                session.Tick(paused, 1);
                session.TrackSeek(0, 1, manual: true);
                session.Tick(paused with { Position = 0, RestartCount = 2 }, 2);
            }

            await WithWindowAsync(folder, server, async (shell, services) =>
            {
                var source = services.Settings.ActiveSource!;
                Check(source.IsFnTv && source.Secret == First.Token && new Uri(source.Address).Port == 80,
                    "FnTV session or port did not survive restart.");
                var item = new PlayItem("Movie", "movie", source);
                await using (var brief = new MediaSession(services, item))
                {
                    await brief.PrepareAsync(default);
                    brief.Tick(paused with { Position = .3 }, 1);
                }
                await using (var playback = new MediaSession(services, item))
                {
                    await playback.PrepareAsync(default);
                    Check(playback.ResumeAt == 51, "Brief open reset the FnTV resume point.");
                    Rewind(playback);
                }
                await using var reopened = new MediaSession(services, item);
                await reopened.PrepareAsync(default);
                Check(reopened.ResumeAt == 0 && !server.Invalid, "FnTV did not synchronize a confirmed rewind.");
                server.ShowSeries = true;
                server.FnPosition = 1;
                await using (var episode = new MediaSession(services, new PlayItem("Episode", "latest", source)))
                {
                    await episode.PrepareAsync(default);
                    Check(episode.ResumeAt == 1, "A real one-second episode position was discarded.");
                    Rewind(episode);
                }
                Check(server.FnPosition == 0, "A confirmed episode rewind must clear the server position.");
                services.Settings.ReportProgress = false;
                services.Save();
                server.FnPosition = 42;
                foreach (var id in new[] { "first", "latest" })
                {
                    await using var local = new MediaSession(services, new PlayItem("Episode", id, source));
                    await local.PrepareAsync(default);
                    local.Tick(paused, 1);
                }
                Check(server.FnPosition == 42, "Local episode progress was uploaded with sync off.");
            });
            await WithWindowAsync(folder, server, async (shell, services) =>
            {
                var client = services.Emby!;
                Check((await client.ResumeAsync()).Items.Single().Id == "latest", "Wrong local resume card.");
                Click(Find(shell.Page, "本机跨季测试"));
                await ReadyAsync(shell);
                await UntilAsync(() => shell.Page.PlaybackSelection.TargetId != null, "Series did not load.");
                var selected = shell.Page.PlaybackSelection.TargetId;
                Check(selected == "latest", $"Local shelf resumes S02E07 (latest), but series details selected {selected}.");
                var season = Children<ComboBox>(shell.Page).Single(c => AutomationProperties.GetName(c) == "选择季");
                season.SelectedIndex = 0;
                await UntilAsync(() => shell.Page.PlaybackSelection.TargetId == "first", "Explicit season was ignored.");

                var episode = new PlayItem("Episode", "latest", services.Settings.ActiveSource!);
                await using (var rewind = new MediaSession(services, episode))
                {
                    await rewind.PrepareAsync(default);
                    Check(rewind.ResumeAt == 51, "Local resume was replaced by server progress.");
                    Rewind(rewind);
                }
                var previous = (await client.ResumeAsync()).Items.Single();
                Check(previous.Id == "first" && previous.Resume == 51 && server.FnPosition == 42,
                    "A local rewind must preserve the older episode and leave the server untouched.");
                services.Settings.ReportProgress = true;
                services.Save();
            });
            await WithWindowAsync(folder, server, async (shell, services) =>
            {
                Click(Find(shell.Page, "本机跨季测试"));
                await ReadyAsync(shell);
                await UntilAsync(() => shell.Page.PlaybackSelection.TargetId == "latest",
                    "The server's current episode should take priority over an older episode with progress.");
                Check(!server.Invalid && !server.FnScanStarted.Task.IsCompleted,
                    "Brief opens, rewinds and local-only playback must not request a duration scan.");
                var last = new MediaSession(services, new PlayItem("Episode", "latest", services.Settings.ActiveSource!));
                await last.PrepareAsync(default);
                last.Tick(paused, 1);
                var closing = last.DisposeAsync().AsTask();
                await server.FnScanStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await closing.WaitAsync(TimeSpan.FromSeconds(2));
                Check(server.FnPosition == 51 && !server.FnScanEnded.Task.IsCompleted,
                    "Session shutdown waited for the metadata scan or lost the final progress.");
            });
            await server.FnScanEnded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            profile.Delete(recursive: true);
        }
        Console.WriteLine("PASS  Offline Emby forms, correction, cancellation, token persistence, switching and removal.");
        Console.WriteLine("PASS  FnTV LAN login, saved HTTP port, brief open and confirmed rewind.");
        Console.WriteLine("PASS  FnTV real one-second position, cross-season local resume and server selection.");
        Console.WriteLine("PASS  FnTV stop saves the final position without waiting for a stalled duration scan.");
    }

    private static async Task WithWindowAsync(string folder, Server server, Func<MainWindow, PlayerServices, Task> test)
    {
        using var services = new PlayerServices(folder, new HttpClient(server, disposeHandler: false));
        var shell = new MainWindow(services) { Width = 1290, Height = 838 };
        HideFromDesktop(shell);
        try
        {
            shell.Show();
            await ReadyAsync(shell);
            Check(Hidden(shell), "Main test window is outside the off-screen test area.");
            await test(shell, services);
        }
        finally { shell.Close(); }
    }

    private static LibrarySource Saved(string folder, Account active, params Account[] expected)
    {
        var saved = new SettingsStore(folder).Value;
        Check(saved.Sources.Count == expected.Length && saved.ActiveSource?.UserId == active.Id,
            "Unexpected on-disk account selection.");
        byte[] encrypted = File.ReadAllBytes(Path.Combine(folder, "profile.bin"));
        foreach (var account in expected)
        {
            var source = saved.Sources.Single(s => s.UserId == account.Id);
            Check(source.UserName == account.Name && source.Secret == account.Token && source.Address == Origin &&
                !string.IsNullOrEmpty(source.DeviceId) && encrypted.AsSpan().IndexOf(Encoding.UTF8.GetBytes(account.Token)) < 0,
                "Invalid stored server identity or unprotected token.");
        }
        var json = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
        try { Check(json.AsSpan().IndexOf("OnlyInPw"u8) < 0, "A password reached the saved profile."); }
        finally { CryptographicOperations.ZeroMemory(json); }
        return saved.ActiveSource!;
    }

    private static async Task SwitchAsync(MainWindow shell, Account? account)
    {
        Check(shell.Footer.Children.Count == 1, "The sidebar footer should only contain Settings.");
        Click(Find(shell.Footer, "设置"));
        await ReadyAsync(shell);
        Click(Find(shell.Page, "媒体库"));
        await ReadyAsync(shell);
        Check(Text(shell.Page, ServerName), "The library settings did not identify the current server.");
        await DialogAsync(shell, Find(shell.Page, "切换服务器"), "切换服务器", sheet =>
        {
            Button choice = account == null ? Find(sheet, "本地用户")
                : Children<Button>(sheet.Body).Single(btn => AutomationProperties.GetName(btn) == ServerName &&
                    Text(btn, account.Name));
            Click(choice);
            return Task.CompletedTask;
        });
    }

    private static Button AccountButton(MainWindow shell, Account account, string name) =>
        Find(shell.Page.Children.OfType<Border>().Single(row => Text(row, account.Name)), name);

    private static Task RemoveAsync(MainWindow shell, Account account, bool confirm) =>
        DialogAsync(shell, AccountButton(shell, account, "移除"), "移除媒体源", sheet =>
        {
            Click(Find(sheet, confirm ? "移除" : "取消"));
            return Task.CompletedTask;
        });

    private static PasswordBox Fill(Sheet sheet, Account account, string password, bool existing = false)
    {
        var fields = Children<TextBox>(sheet.Body).ToArray();
        var address = fields.Single(f => AutomationProperties.GetName(f) == "服务器地址");
        var user = fields.Single(f => AutomationProperties.GetName(f) == "用户名");
        var secret = Children<PasswordBox>(sheet.Body).Single();
        Check(secret.Password.Length == 0 && address.IsReadOnly == existing && user.IsReadOnly == existing,
            "Credential fields have the wrong initial state.");
        if (existing)
            Check(address.Text == Origin && user.Text == account.Name, "Wrong account selected for reauthentication.");
        else
        {
            address.Text = "https://cinema.invalid/site/web/index.html";
            user.Text = " " + account.Name + " ";
        }
        secret.Password = password;
        return secret;
    }

    internal static async Task DialogAsync(MainWindow shell, Button open, string title, Func<Sheet, Task> act)
    {
        // ShowDialog pumps a nested dispatcher. Schedule the interaction first and close the modal
        // window even when an assertion fails, so the outer test can report the original failure.
        var work = shell.Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                var sheet = shell.OwnedWindows.OfType<Sheet>().Single();
                Check(sheet.Title == title && Hidden(sheet), "Unexpected or incorrectly positioned account dialog.");
                sheet.UpdateLayout();
                await act(sheet);
                await UntilAsync(() => !sheet.IsVisible, "The modal form did not close.");
            }
            finally
            {
                foreach (var sheet in shell.OwnedWindows.OfType<Sheet>().ToArray()) sheet.Close();
            }
        }, DispatcherPriority.ApplicationIdle).Task.Unwrap();
        Click(open);
        await work;
        await ReadyAsync(shell);
    }

    private static async Task ReadyAsync(MainWindow window)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await UntilAsync(() => !window.Busy.IsVisible, "Account page did not finish rendering.");
        window.UpdateLayout();
    }

    private static async Task UntilAsync(Func<bool> ready, string message)
    {
        var timer = Stopwatch.StartNew();
        while (!ready())
        {
            Check(timer.Elapsed < TimeSpan.FromSeconds(8), message);
            await Task.Delay(20);
        }
    }

    private static void Click(Button button)
    {
        Check(button.IsVisible && button.IsEnabled, "Account action unavailable.");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static Button Find(DependencyObject root, string name) =>
        Children<Button>(root).FirstOrDefault(b => AutomationProperties.GetName(b) == name)
            ?? throw new InvalidOperationException("Missing account action " + name);

    private static bool Text(DependencyObject root, string value) =>
        Children<TextBlock>(root).Any(t => t.Text.Contains(value, StringComparison.Ordinal));

    private static IEnumerable<T> Children<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T result) yield return result;
            foreach (var nested in Children<T>(child)) yield return nested;
        }
    }

    private sealed class Server : HttpMessageHandler
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ConcurrentQueue<string> Views = new(), Logouts = new();
        private readonly ConcurrentDictionary<string, string> _devices = new(), _tokens = new();
        internal int Authentications, Rejected;
        internal volatile bool Invalid;
        internal int FnPosition = 51;
        internal bool ShowSeries;
        internal readonly TaskCompletionSource FnScanStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource FnScanEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private async Task<HttpResponseMessage> FnTvAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path is not ("/v/api/v1/server/info" or "/v/api/v1/login"))
                Check(request.Headers.GetValues("Authorization").Single() == First.Token, "Wrong FnTV token.");
            if (path == "/v/api/v1/play/record")
                FnPosition = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("ts").GetInt32();
            if (path == "/v/api/v1/stream")
            {
                FnScanStarted.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                finally { FnScanEnded.TrySetResult(); }
            }
            var show = new { guid = "show", type = "TV", title = "本机跨季测试" };
            var first = new { guid = "first", type = "Episode", parent_guid = "s1", grand_guid = "show", season_number = 1, episode_number = 2 };
            var older = new { guid = "older", type = "Episode", parent_guid = "s2", season_number = 2, episode_number = 4, ts = 1 };
            var latest = new { guid = "latest", type = "Episode", parent_guid = "s2", grand_guid = "show",
                season_number = 2, episode_number = 7, ts = FnPosition, title = "第七集" };
            object data = path switch
            {
                "/v/api/v1/item/list" when ShowSeries => new[] { show },
                "/v/api/v1/item/show" => show,
                "/v/api/v1/season/list/show" => new[]
                {
                    new { guid = "s1", type = "Season", parent_guid = "show", title = "第一季", season_number = 1 },
                    new { guid = "s2", type = "Season", parent_guid = "show", title = "第二季", season_number = 2 }
                },
                "/v/api/v1/episode/list/s1" => new[] { first },
                "/v/api/v1/episode/list/s2" => new object[] { older, latest },
                "/v/api/v1/play/list" when ShowSeries && FnPosition > 0 => new[] { latest },
                "/v/api/v1/item/first" => first,
                "/v/api/v1/item/latest" => latest,
                "/v/api/v1/server/info" => new { guid = "nas" },
                "/v/api/v1/login" => new { token = First.Token },
                "/v/api/v1/mediadb/list" or "/v/api/v1/item/list" or "/v/api/v1/play/list" => Array.Empty<object>(),
                "/v/api/v1/item/movie" => new { guid = "movie", type = "Movie", title = "Movie" },
                "/v/api/v1/play/info" => new { media_guid = "file", ts = FnPosition, item = new { duration = 0 } },
                "/v/api/v1/play/record" => true,
                _ => throw new InvalidOperationException("Unexpected FnTV request.")
            };
            return Json(new { code = 0, data });
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            try
            {
                var uri = request.RequestUri!;
                if (uri.GetLeftPart(UriPartial.Authority) == "http://192.168.1.2")
                    return await FnTvAsync(request, ct);
                Check(uri.AbsoluteUri.StartsWith(Origin, StringComparison.Ordinal) &&
                    !uri.Query.Contains("OnlyInPw", StringComparison.Ordinal), "Unexpected authentication target.");
                string route = uri.AbsolutePath["/site/emby/".Length..];
                string identification = request.Headers.GetValues("Authorization").Single();
                const string marker = "DeviceId=\"";
                int start = identification.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
                string device = identification[start..identification.IndexOf('"', start)];
                Check(start >= marker.Length && device.Length > 0, "Client device missing.");
                string? token = request.Headers.TryGetValues("X-Emby-Token", out var values) ? values.Single() : null;
                if (route is "System/Info/Public" or "Users/AuthenticateByName")
                {
                    Check(token == null && !identification.Contains("UserId=", StringComparison.Ordinal),
                        "A private session was attached to a public request.");
                    if (route == "System/Info/Public") return Json(new { Id = "offline", ServerName });
                    Check(request.Method == HttpMethod.Post, "Unexpected authentication method.");
                    Interlocked.Increment(ref Authentications);
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                    string? name = body.RootElement.GetProperty("Username").GetString();
                    string? password = body.RootElement.GetProperty("Pw").GetString();
                    var account = name == First.Name ? First : Second;
                    Check(account.Name == name, "Unexpected username.");
                    if (account == First && password == Wrong)
                    {
                        Interlocked.Increment(ref Rejected);
                        return new(HttpStatusCode.Unauthorized) { Content = new StringContent("password private-response") };
                    }
                    Check(_devices.GetOrAdd(account.Id, device) == device, "Reauthentication changed device.");
                    if (account == First && password == Pending)
                    {
                        Started.TrySetResult();
                        try { await Task.Delay(Timeout.Infinite, ct); }
                        finally { if (ct.IsCancellationRequested) Canceled.TrySetResult(); }
                    }
                    bool renew = account == Second && password == NewPassword;
                    Check(password == account.Password || renew, "The form changed the submitted password.");
                    string issued = _tokens[account.Id] = renew ? NewToken : account.Token;
                    return Json(new { ServerId = "offline", User = new { account.Id, account.Name }, AccessToken = issued });
                }

                var user = identification.Contains($"UserId=\"{First.Id}\"", StringComparison.Ordinal) ? First : Second;
                Check(identification.Contains($"UserId=\"{user.Id}\"", StringComparison.Ordinal) &&
                    token == _tokens[user.Id] && device == _devices[user.Id], "Incorrect credential or device.");
                if (route == "Sessions/Logout" && request.Method == HttpMethod.Post)
                {
                    _tokens.TryRemove(user.Id, out _);
                    Logouts.Enqueue(user.Id);
                    return new(HttpStatusCode.NoContent);
                }
                Check(request.Method == HttpMethod.Get && (route == $"Users/{user.Id}/Views" ||
                    route == $"Users/{user.Id}/Items" || route == $"Users/{user.Id}/Items/Resume" ||
                    route == "Shows/NextUp" && uri.Query.Contains("UserId=" + user.Id, StringComparison.Ordinal)),
                    "Account loaded an unrelated resource.");
                if (route.EndsWith("/Views", StringComparison.Ordinal)) Views.Enqueue(user.Id);
                return Json(new { Items = Array.Empty<object>(), TotalRecordCount = 0 });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { Invalid = true; throw; }
        }

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
