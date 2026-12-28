using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Desktop.Services;
using LovisPlayer.Testing;
using static LovisPlayer.Testing.PikPakFixture;

namespace LovisPlayer.UiTests;

internal static partial class Program
{
    private static async Task PikPakAsync()
    {
        using var sheets = new OffscreenSheets();
        using var art = Application.GetResourceStream(new Uri("pack://application:,,,/LovisPlayer;component/Assets/Horizon.png")).Stream;
        using var png = new MemoryStream();
        art.CopyTo(png);
        using var server = new PikPakFixture(await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "HDR10.mp4")), png.ToArray());
        var profile = Directory.CreateTempSubdirectory("LovisPlayer-PikPak-");
        PlayerSettings Saved() => new SettingsStore(profile.FullName).Value;
        async Task OpenWindowAsync(Func<MainWindow, PlayerServices, Task> test)
        {
            using var http = new HttpClient(server, disposeHandler: false);
            using var services = new PlayerServices(profile.FullName, http) { CreateRelay = () => new MediaRelay(http) };
            services.Settings.Player.Mute = true;
            services.Settings.AutoCheckUpdates = false;
            var shell = new MainWindow(services)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -24000,
                Top = -24000,
                ShowActivated = false,
                ShowInTaskbar = false,
                Width = 1290,
                Height = 838,
                LaunchPikPakBrowser = server.Browser
            };
            try
            {
                shell.Show();
                await Idle(shell);
                await test(shell, services);
            }
            finally { shell.Close(); }
        }
        static Task Dialog(MainWindow shell, string label, string title, Func<Sheet, Task> action) =>
            AccountFlowTests.DialogAsync(shell, FindButtons(shell.Page, label).Single(), title, action);
        try
        {
            await OpenWindowAsync(async (shell, services) =>
            {
                await ClickAsync(shell, "媒体源");
                await CaptureAsync(shell, "pikpak-sources");
                await Dialog(shell, "连接 PikPak", "连接 PikPak", async sheet =>
                {
                    Check(!Descendants<PasswordBox>(sheet).Any(), "password form in desktop app");
                    await CaptureAsync(sheet, "pikpak-connect");
                    Fire(FindButtons(sheet, "在浏览器中授权").Single());
                    Check(Text(sheet, "等待浏览器授权") && server.State != null, "missing authorization status");
                    Fire(FindButtons(sheet, "取消").Single());
                });
                Check(services.Settings.Sources.Count == 0 && server.Connections == 0, "cancel added an account");
                await Dialog(shell, "连接 PikPak", "连接 PikPak", async sheet =>
                {
                    Fire(FindButtons(sheet, "在浏览器中授权").Single());
                    await server.CallbackAsync();
                });
                var account = services.Settings.Sources.Single();
                Check(account.Kind == SourceKind.PikPak && account.Name == "PikPak" && server.RootReads == 1 &&
                    Saved().Sources.Single().Secret == FirstRefresh, "first directory or DPAPI round trip");
                await ClickAsync(shell, FolderName);
                Require(shell, VideoName);
                Check(!Text(shell.Page, "folder%") && !Text(shell.Page, Subject) && server.LinkReads == 0,
                    "private identifier on screen or video loaded before playback");
                await Until(() => Posters(shell) == 5, () => $"PikPak previews {Posters(shell)}/5, " +
                    $"expired {server.StaleReads}, fresh {server.RefreshedReads}, links {server.ProbeLinks}, bytes {server.ProbeBytes}");
                Check(server.StaleReads == 1 && server.RefreshedReads == 1 && server.PictureThumbs == 1 &&
                    server.PictureReads == 0 && server.ProbeLinks == 1 && server.ProbeBytes is > 0 and <= VideoPreviewBudget.Limit,
                    "thumbnail priority, preview transfer or premature photo read");
                int bytesRead = server.ProbeBytes;
                await CaptureAsync(shell, "pikpak-folder");
                Fire(FindButtons(shell.Page, PictureName).Single());
                var viewer = Descendants<PictureViewer>(shell).Single();
                Image Photo() => Descendants<Image>(viewer).Single();
                await Until(() => Photo().Source is BitmapSource { PixelWidth: > 480 });
                Check(server.PictureReads == 1 && !shell.Scroller.IsVisible && Text(viewer, "2 / 2"), "picture not opened in place");
                await CaptureAsync(shell, "pikpak-photo");
                Fire(FindButtons(viewer, "放大图片").Single());
                Check(Photo().RenderTransform.Value.M11 > 1, "zoom control");
                Fire(FindButtons(viewer, "适应窗口").Single());
                Check(Photo().RenderTransform.Value.M11 == 1, "fit control");
                Fire(FindButtons(viewer, "上一张").Single());
                await Until(() => Photo().Source != null && Text(viewer, "1 / 2"));
                void KeyPress(Key key) => viewer.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
                    PresentationSource.FromVisual(viewer), Environment.TickCount, key)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                KeyPress(Key.Right);
                await Until(() => Photo().Source != null && Text(viewer, "2 / 2"));
                KeyPress(Key.Escape);
                Check(shell.Scroller.IsVisible && !Descendants<PictureViewer>(shell).Any() && services.Settings.History.Count == 0,
                    "viewer changed playback history or left the folder");
                await ClickAsync(shell, "切换列表");
                await Until(() => Posters(shell) == 5, () => "PikPak list thumbnails missing");
                Check(server.ProbeLinks == 1 && server.ProbeBytes == bytesRead && server.StaleReads == 1, "cache not shared");
                await CaptureAsync(shell, "pikpak-list");
                Fire(FindButtons(shell.Page, PictureName).Single());
                viewer = Descendants<PictureViewer>(shell).Single();
                await Until(() => Photo().Source != null);
                Fire(FindButtons(viewer, "关闭图片").Single());
                await VerifyPikPakViewportAsync(shell, services, account, server);

                server.RejectAccess = true;
                await Task.Run(() => services.Files.BrowseAsync(account));
                Check(Saved().Sources.Single().Secret == SecondRefresh && server.Refreshes == 1, "background token rotation not saved");
                string bytes = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(Path.Combine(profile.FullName, "profile.bin")));
                Check(!bytes.Contains(SecondRefresh) && !bytes.Contains(Subject), "plaintext credentials on disk");
                Fire(FindButtons(shell.Page, VideoName + ".mp4").Single());
                var player = Application.Current.Windows.OfType<PlayerWindow>().Single();
                bool closed = false;
                player.Closed += (_, _) => closed = true;
                try
                {
                    var overlay = player.OwnedWindows.OfType<PlayerOverlay>().Single();
                    // The rail stops updating while the HUD is hidden. The decoder clock keeps running.
                    await Until(() => player.State.Position > 3.5 || overlay.ErrorButtons.IsVisible, () => "PikPak playback did not start");
                    Check(player.State.Position > 3 && overlay.NameLabel.Text.Contains(VideoName) && overlay.Next.IsEnabled,
                        "playback, title or queue unavailable");
                    Check(server.LinkReads == 2, "unexpected number of media link requests");
                    Fire(overlay.Toggle);
                    Fire(overlay.Subtitle);
                    await Until(() => Text(overlay.DrawerItems, "zh-Hans"), () => "PikPak subtitle not loaded");
                    Check(!Text(overlay.DrawerItems, "subtitle:"), "file ID visible in subtitle track");
                }
                finally
                {
                    if (!closed) player.Close();
                    await Until(() => closed);
                }
                await Idle(shell);
                var persisted = Saved();
                var history = persisted.History.Single();
                string data = JsonSerializer.Serialize(persisted);
                Check(history.SourceId == account.Key && history.Resume >= 3 && history.Title == VideoName &&
                    !data.Contains("sig=") && !data.Contains("cdn.invalid") && !data.Contains("fixture."),
                    "history lost or leaked signed URL");
                await ClickAsync(shell, "媒体源");
                await CaptureAsync(shell, "pikpak-connected");
            });

            // Reopen the encrypted profile with a new HTTP client, session cache and window.
            await OpenWindowAsync(async (shell, services) =>
            {
                var account = services.Settings.Sources.Single();
                var history = services.Settings.History.Single();
                int requests = server.ProbeRequests;
                await ClickAsync(shell, "播放历史");
                await Until(() => Posters(shell) > 0, () => "cached PikPak history thumbnail missing");
                Check(server.ProbeRequests == requests && server.LinkReads == 2 && server.Refreshes == 1,
                    "history opened the drive before playback");
                Fire(FindButtons(shell.Page, VideoName).Single());
                await Until(() => Application.Current.Windows.OfType<PlayerWindow>().Any(), () => "PikPak history did not launch");
                var player = Application.Current.Windows.OfType<PlayerWindow>().Single();
                bool closed = false;
                player.Closed += (_, _) => closed = true;
                try
                {
                    var overlay = player.OwnedWindows.OfType<PlayerOverlay>().Single();
                    await Until(() => player.State is { Started: true, Seeking: false, Position: > 0 } || overlay.ErrorButtons.IsVisible);
                    Check(player.State.Position >= history.Resume - 1 && overlay.Next.IsEnabled && server.LinkReads == 3 &&
                        server.Refreshes == 2 && server.Connections == 1 && Saved().Sources.Single().Secret == server.Refresh,
                        "cold start did not refresh, restore position and rebuild the queue");
                }
                finally
                {
                    if (!closed) player.Close();
                    await Until(() => closed);
                }
                await Idle(shell);
                await ClickAsync(shell, "媒体源");
                string previous = account.Secret;
                await Dialog(shell, "重新授权", "重新授权 PikPak", async sheet =>
                {
                    server.User = "a-different-account";
                    Fire(FindButtons(sheet, "在浏览器中授权").Single());
                    await server.CallbackAsync();
                    await Until(() => Text(sheet, "账号与原账号不同"));
                    Fire(FindButtons(sheet, "取消").Single());
                });
                Check(Saved().Sources.Single().Secret == previous, "wrong account replaced the original token");
                server.User = Subject;
                server.Refresh = previous;
                server.RejectAccess = server.RejectRefresh = true;
                await InvokeAsync(shell, FindButtons(shell.Page, "打开").Single());
                Require(shell, "PikPak 需要重新授权");
                Check(Saved().Sources.Single().Secret == "", "revoked grant persisted");
                server.RejectAccess = server.RejectRefresh = false;
                await Dialog(shell, "重新授权", "重新授权 PikPak", async sheet =>
                {
                    Fire(FindButtons(sheet, "在浏览器中授权").Single());
                    await server.CallbackAsync();
                });
                Check(Saved().Sources.Single().Key == account.Key && Saved().History.Single().Key == history.Key &&
                    account.Secret == "", "reauthorization lost history or kept a stale session");
                await ClickAsync(shell, "媒体源");
                await Dialog(shell, "移除", "移除媒体源", sheet =>
                {
                    Fire(FindButtons(sheet, "移除").Single());
                    return Task.CompletedTask;
                });
                Check(server.Revokes == 1 && Saved().Sources.Count == 0 && Saved().History.Count == 0,
                    "removal did not clear credentials or history");
            });

            // Missing profile data must not stand in for the file gateway's authorization decision.
            server.OpaqueAccess = true;
            server.UserInfoStatus = System.Net.HttpStatusCode.Forbidden;
            await OpenWindowAsync(async (shell, services) =>
            {
                await ClickAsync(shell, "媒体源");
                await Dialog(shell, "连接 PikPak", "连接 PikPak", async sheet =>
                {
                    server.ApiError = System.Net.HttpStatusCode.Forbidden;
                    Fire(FindButtons(sheet, "在浏览器中授权").Single());
                    await server.CallbackAsync();
                    await Until(() => Text(sheet, "HTTP 403"), () => "file denial did not reach the connection form");
                    Check(!Text(sheet, "private-text") && Saved().Sources.Count == 0, "saved a refused connection");
                    server.ApiError = null;
                    Fire(FindButtons(sheet, "在浏览器中授权").Single());
                    await server.CallbackAsync();
                });
                var isolated = services.Settings.Sources.Single();
                Check(isolated.UserId.Length == 0, "guessed an account identifier");
                await ClickAsync(shell, FolderName);
                Require(shell, VideoName);
                await ClickAsync(shell, "媒体源");
                await Dialog(shell, "重新授权", "重新授权 PikPak", async sheet =>
                {
                    Check(Text(sheet, "独立的媒体源"), "missing notice about unidentified accounts");
                    Fire(FindButtons(sheet, "在浏览器中授权").Single());
                    await server.CallbackAsync();
                });
                var sources = Saved().Sources;
                Check(sources.Count == 2 && sources[0].Key == isolated.Key && sources[1].Key != isolated.Key &&
                    sources[1].Name != isolated.Name, "reconnecting an unknown account overwrote an existing source");
            });
        }
        finally { profile.Delete(recursive: true); }
        Console.WriteLine("PASS  PikPak WPF forms, DPAPI, photos, visible previews, disk cache, playback, subtitles, history and removal.");
    }

    private static async Task VerifyPikPakViewportAsync(MainWindow shell, PlayerServices services, LibrarySource account,
        PikPakFixture server)
    {
        var folder = (await services.Files.BrowseAsync(account)).Single();
        var entry = (await services.Files.BrowseAsync(account, folder.Path)).Single(i => i.Name.EndsWith("10.mkv"));
        var cached = services.PikPakArt.For(account, entry)!;
        bool miss = false;
        using (var disk = new ArtCache(Path.Combine(services.Store.DirectoryPath, "art")))
        {
            var frame = await disk.GetAsync(cached with { Load = _ => { miss = true; return Task.FromResult(Array.Empty<byte>()); } },
                CancellationToken.None);
            Check(!miss && frame is { IsFrozen: true } && Math.Max(frame.PixelWidth, frame.PixelHeight) == 480,
                "missing disk cache for generated frame");
        }

        // Place a new revision just below the viewport (inside normal poster overscan).
        var revision = new LibraryEntry
        {
            Name = entry.Name,
            Path = entry.Path,
            Title = entry.Title,
            IsVideo = true,
            Modified = DateTimeOffset.UtcNow
        };
        var art = services.PikPakArt.For(account, revision)!;
        int requests = server.ProbeRequests, links = server.ProbeLinks, cancelled = server.ProbeCancelled;
        var image = Poster.Cover();
        var tile = new Grid { Height = 108, Width = 192, Children = { image } };
        var spacer = new Border { Height = shell.Scroller.ViewportHeight };
        var page = shell.Page;
        using var lifetime = new CancellationTokenSource();
        Poster.WhenNearViewport(image, art, services.Art, lifetime.Token);
        server.HoldProbe = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            page.Children.Add(spacer);
            page.Children.Add(tile);
            await Idle(shell);
            spacer.Height = Math.Max(0, spacer.Height + shell.Scroller.ViewportHeight + 52 -
                tile.TranslatePoint(new Point(), shell.Scroller).Y);
            await Idle(shell);
            await Task.Delay(360);
            Check(tile.TranslatePoint(new Point(), shell.Scroller).Y > shell.Scroller.ViewportHeight &&
                server.ProbeLinks == links && server.ProbeRequests == requests, "offscreen video was opened");
            shell.Scroller.ScrollToEnd();
            await Until(() => server.ProbeRequests > requests, () => "visible frame was not requested");
            shell.Scroller.ScrollToTop();
            await Until(() => server.ProbeCancelled > cancelled, () => "scroll did not cancel a pending video read");
            Check(image.Source == null, "completion delivered to a hidden row");
            server.HoldProbe = null;
            shell.Scroller.ScrollToEnd();
            await Until(() => image.Source != null, () => "visible frame did not resume");
            Check(server.ProbeLinks == links + 2, "unexpected preview retries");
            var target = await services.Files.ResolveAsync(account, entry.Path);
            string directory = Path.Combine(services.Store.DirectoryPath, "art");
            for (int attempt = 0; attempt < VideoPreviewBudget.MaxBlocks; attempt++)
            {
                using var reopened = new ArtCache(directory);
                var budget = reopened.PreviewBudget("failed-sample");
                await PreviewInput.OpenAsync(services.Http, target, budget, lifetime.Token);
            }
            using var verify = new ArtCache(directory);
            Check(verify.PreviewBudget("failed-sample").Remaining == 0, "restart reset the video allowance");
        }
        finally
        {
            lifetime.Cancel();
            server.HoldProbe?.TrySetResult();
            server.HoldProbe = null;
            page.Children.Remove(tile);
            page.Children.Remove(spacer);
            shell.Scroller.ScrollToTop();
            await Idle(shell);
        }
    }
}
