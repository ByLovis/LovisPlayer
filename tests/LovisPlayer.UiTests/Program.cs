using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

/// <summary>In-process WPF regression harness. Isolated DPAPI profile and no real account by default.</summary>
internal static partial class Program
{
    private static string? _captures;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(28);

    [STAThread]
    public static int Main(string[] args)
    {
        // This opt-in check uses the desktop account. Keep failures out of the WPF
        // harness's exception/stack reporter, and never fall through to fixture tests.
        if (args is ["--live-pikpak", ..]) return LivePikPakTests.RunAsync(args).GetAwaiter().GetResult();
        if (args is ["--track-backlog"] or ["--audio-preread", ..])
        {
            try
            {
                if (args[0] == "--audio-preread") AudioPrereadAsync(args.ElementAtOrDefault(1)).GetAwaiter().GetResult();
                else CheckBacklogAsync(Console.ReadLine()).GetAwaiter().GetResult();
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex is TestFailure ? ex.Message : ex.GetType().Name);
                return 1;
            }
        }
        var wpf = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (var name in new[] { "Colors", "Controls" })
            wpf.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/LovisPlayer;component/Theme/{name}.xaml")
            });
        bool live = args is ["--live" or "--live-seek", _, ..];
        var background = new BackgroundWindows(wpf);
        if (args is ["--capture" or "--layout", _] or ["--accounts" or "--transport" or "--auto-skip" or "--logos" or "--surfaces" or "--sidebar" or "--smooth" or "--telemetry" or "--subtitle-position" or "--translation" or "--tracks" or "--library-selection" or "--video-glass" or "--pikpak", "--capture", _] or ["--live" or "--tracks", _, "--capture", _]
            or ["--live-captions", _, _, _, "--capture", _])
        {
            _captures = Path.GetFullPath(args[^1]);
            Directory.CreateDirectory(_captures);
        }

        int result = 1;
        // A timeout running on a blocked STA would itself be unable to fire.
        long heartbeat = Environment.TickCount64;
        var pulse = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Normal,
            (_, _) => Interlocked.Exchange(ref heartbeat, Environment.TickCount64), wpf.Dispatcher);
        using var watchdog = live ? null : new System.Threading.Timer(_ =>
        {
            if (Environment.TickCount64 - Interlocked.Read(ref heartbeat) < 45_000) return;
            Console.Error.WriteLine("FAIL  Offline WPF dispatcher did not respond for 45 s.");
            Environment.Exit(124);
        }, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        pulse.Start();
        wpf.DispatcherUnhandledException += (_, e) =>
        {
            Console.Error.WriteLine(e.Exception.GetType().Name);
            Console.Error.WriteLine(e.Exception.StackTrace);
        };
        wpf.Startup += async (_, _) =>
        {
            try
            {
                if (args is ["--driver-host"] or ["--driver-host", "player"]) await DriverHost.RunAsync(args.Length == 2);
                else if (args is ["--driver-host", ..]) throw new TestFailure("Usage: --driver-host [player]");
                else if (args is ["--live-captions", _, _, _] or ["--live-captions", _, _, _, "--capture", _])
                    await LiveCaptionTests.RunAsync(args[1], args[2], args[3]);
                else if (args is ["--open-link"]) await OpenLinkAsync(Console.ReadLine());
                else if (args is ["--source-threads"]) await SourceThreadChecksAsync();
                else if (args is ["--speech-settings"]) await SpeechSettingsChecksAsync();
                else if (args is ["--corners"]) await CornerChecksAsync(Console.ReadLine());
                else if (args is ["--cache-settings"]) await CacheSettingsChecksAsync();
                else if (args is ["--seek-preread"] or ["--seek-preread", _]) await SeekPrereadAsync(args.ElementAtOrDefault(1));
                else if (args is ["--large-emby", var modelPath, var cacheMode]) await LargeEmbyAsync(modelPath, cacheMode);
                else if (args is ["--large-emby", ..]) throw new TestFailure("Expected model path and mode.");
                else if (args is ["--cache-limit", "256" or "512" or "1024" or "2048" or "4096" or "8192"])
                    await StreamTranslationAsync(Console.ReadLine(), 4, int.Parse(args[1]), args[0]);
                else if (args is ["--stream-translation", _, _,
                    "--speech" or "--speech-ahead" or "--emby-audio" or "--separation" or "--separation-seek" or "--separation-full", var speechModel])
                    await StreamTranslationAsync(Console.ReadLine(), int.Parse(args[1]), int.Parse(args[2]), args[3], speechModel);
                else if (args is ["--stream-translation", _, _] or ["--stream-translation", _, _, "--sidecar" or "--advance" or "--emby" or "--buffer-compare" or "--steady" or "--wide-buffer" or "--separation-end"])
                    await StreamTranslationAsync(Console.ReadLine(), int.Parse(args[1]), int.Parse(args[2]), args.Last());
                else if (args is ["--live-models"])
                {
                    var root = Directory.CreateTempSubdirectory("LovisPlayer-real-catalog-");
                    try
                    {
                        using var app = new PlayerServices(root.FullName);
                        app.Settings.SubtitleTranslation = new() { Endpoint = SubtitleTranslationOptions.OpenAiBase };
                        await StreamModelChecks.RunAsync(app);
                    }
                    finally { root.Delete(recursive: true); }
                }
                else if (args is ["--caption-checks"])
                {
                    await CaptionChecksAsync();
                    await SubtitlePositionTests.RunAsync();
                }
                else if (args is ["--live-captions", ..]) throw new TestFailure("Usage: --live-captions <tiny.bin> <clip> <expected> [--capture <folder>]");
                else if (args is ["--live-seek", var origin]) await LiveTransportTests.RunAsync(origin, ReadSecret);
                else if (args is ["--live-seek", ..]) throw new TestFailure("Usage: --live-seek https://emby.example.org");
                else if (args is ["--danmu-render"])
                {
                    Console.WriteLine("Enter danmu_api base address. Input is hidden.");
                    await DanmuRenderTests.RunAsync(ReadSecret());
                }
                else if (args is ["--measure-hud", var hudDirectory]) await PlayerPerformanceTests.RunHudAsync(hudDirectory);
                else if (args is ["--measure-hud", var primaryDirectory, "--endurance"])
                    await PlayerPerformanceTests.RunHudAsync(primaryDirectory, endurance: true);
                else if (args is ["--measure-controls", var movement]) await PlayerPerformanceTests.RunControlsAsync(movement);
                else if (args is ["--measure-controls", var primaryControls, "--primary"])
                    await PlayerPerformanceTests.RunControlsAsync(primaryControls, onPrimary: true);
                else if (args is ["--measure-player", var fixtures]) await PlayerPerformanceTests.RunAsync(fixtures);
                else if (args is ["--samples", var directory]) await SamplePackTests.RunAsync(directory);
                else if (args is ["--pikpak"] or ["--pikpak", "--capture", _]) await PikPakAsync();
                else if (args is ["--subtitle-position"] or ["--subtitle-position", "--capture", _]) await SubtitlePositionTests.RunAsync();
                else if (args is ["--translation"] or ["--translation", "--capture", _]) await SubtitleTranslationAsync();
                else if (args is ["--sidebar"] or ["--sidebar", "--capture", _]) await SurfaceChecksAsync(sidebarOnly: true);
                else if (args is ["--measure-library"]) await SurfaceChecksAsync(measure: true);
                else if (args is ["--surfaces"] or ["--surfaces", "--capture", _]) await SurfaceChecksAsync();
                else if (args is ["--measure-fullscreen", var modeDirectory]) await WindowModeTests.RunAsync(modeDirectory);
                else if (args is ["--measure-video-glass", var glassFixtures]) await VideoGlassPerformanceTests.RunAsync(glassFixtures);
                else if (args is ["--video-glass"] or ["--video-glass", "--capture", _]) await VideoGlassTests.RunAsync(_captures);
                else if (args is ["--hud-idle"]) await HudIdleTests.RunAsync();
                else if (args is ["--pinned"]) await PinnedPlayerTests.RunAsync();
                else if (args is ["--window-modes"]) await WindowModeTests.RunAsync();
                else if (args is ["--resize"]) await ResizeTests.RunAsync(includeDisplayModes: true);
                else if (args is ["--measure-scroll"]) await ScrollMotionProbe.RunAsync();
                else if (args is ["--smooth"] or ["--smooth", "--capture", _]) await SmoothScrollTests.RunAsync();
                else if (args is ["--transport", ..]) await TransportTests.RunAsync();
                else if (args is ["--measure-danmu"]) await DanmuCompositionProbe.RunAsync();
                else if (args is ["--danmu-bursts"]) await DanmuMotionTests.RunBurstsAsync();
                else if (args is ["--danmu-motion"]) await DanmuMotionTests.RunAsync();
                else if (args is ["--glass"]) await GlassAsync();
                else if (args is ["--logos", ..]) await LogosAsync();
                else if (args is ["--auto-skip", ..]) await AutoSkipTests.RunAsync();
                else if (args is ["--motion"]) await LibraryMotionAsync();
                else if (args is ["--library-selection"] or ["--library-selection", "--capture", _]) await LibraryMotionAsync(selectionOnly: true);
                else if (args is ["--watch-races"]) await WatchRacesAsync();
                else if (args is ["--accounts"] or ["--accounts", "--capture", _]) await AccountFlowTests.RunAsync();
                else if (args is ["--artwork"]) await ArtworkTests.RunAsync();
                else if (args is ["--controls"]) await PlayerControlsTests.RunAsync();
                else if (args is ["--telemetry"] or ["--telemetry", "--capture", _]) await PlaybackTelemetryTests.RunAsync();
                else if (args is ["--queue"]) await EpisodeQueueTests.RunAsync();
                else if (args is ["--preload"]) await EpisodePreloadTests.RunAsync();
                else if (args is ["--tracks"] or ["--tracks", "--capture", _]) await TrackPickerTests.RunAsync();
                else if (args is ["--tracks", _] or ["--tracks", _, "--capture", _]) await TrackPickerTests.RunAsync(args[1]);
                else await StartAsync(live ? args[1] : null, args is ["--stress"], args is ["--layout", _]);
                if (args is not ["--seek-preread", ..]) background.Verify();
                result = 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine((live || args is ["--large-emby", ..] or ["--seek-preread", ..] or ["--danmu-render"] or ["--stream-translation", ..] or ["--live-models"] or ["--open-link"])
                    && ex is not TestFailure ? ex.GetType().Name : ex.Message);
                Console.Error.WriteLine(ex.StackTrace);
            }
            finally { pulse.Stop(); wpf.Shutdown(result); }
        };
        return wpf.Run();
    }

    private static async Task StartAsync(string? liveOrigin, bool stress, bool layoutOnly)
    {
        if (liveOrigin == null && !layoutOnly) await CaptionChecksAsync();
        string root = Path.Combine(Path.GetTempPath(), "LovisPlayer-test-" + Guid.NewGuid().ToString("N"));
        var offline = liveOrigin == null ? new LibraryHandler() : null;
        if (layoutOnly || _captures != null) offline?.UseTitleArt();
        using var services = new PlayerServices(root, offline != null ? new HttpClient(offline) : null);
        var settings = services.Settings;
        settings.ReportProgress = false;
        settings.Player.Mute = true;
        var shell = new MainWindow(services)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -24000,
            Top = -24000,
            ShowInTaskbar = false,
            ShowActivated = false,
            Width = 1290,
            Height = 838
        };
        EmbyClient? connected = null;
        try
        {
            shell.Show();
            await Idle(shell);
            await CaptureAsync(shell, "home");
            await ClickAsync(shell, "设置");
            await CaptureAsync(shell, "settings");
            if (layoutOnly)
            {
                await ClickAsync(shell, "媒体库");
                await CaptureAsync(shell, "library-options");
            }
            await ClickAsync(shell, "媒体源");
            await CaptureAsync(shell, "sources");
            await ClickAsync(shell, "首页");
            shell.Width = 892; shell.Height = 616;
            await Idle(shell);
            await CaptureAsync(shell, "compact");
            shell.Width = 1290; shell.Height = 838;

            LibrarySource profile;
            if (liveOrigin != null)
            {
                if (!liveOrigin.StartsWith("https://", StringComparison.Ordinal)) throw new TestFailure("Use an HTTPS server.");
                Console.WriteLine("Enter account, then password. Input is hidden.");
                profile = await EmbyClient.LoginAsync(services.Http, liveOrigin, ReadSecret(), ReadSecret(), settings.DeviceId);
                connected = services.ClientFor(profile);
            }
            else
            {
                profile = LibraryHandler.CreateSource();
            }
            settings.Sources.Add(profile);
            services.Select(profile);
            var roundTrip = new SettingsStore(root);
            if (roundTrip.Value.ActiveSource?.Secret != profile.Secret ||
                Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(root, "profile.bin"))).Contains(profile.Secret, StringComparison.Ordinal))
                throw new TestFailure("Settings encryption round trip.");
            await ClickAsync(shell, "首页");
            await Idle(shell);
            Require(shell, "最新电影");
            Require(shell, "最新剧集");
            await Until(() => Posters(shell) >= 5);
            Console.WriteLine($"PASS  Emby home with {Posters(shell)} visible images.");
            if (liveOrigin != null) await ReportLogoAsync(shell, "home");
            await CaptureAsync(shell, "library");
            if (liveOrigin == null) await BackgroundSearchAsync(shell);
            var all = FindButtons(shell.Page, "查看全部").ToList();
            if (all.Count < 2) throw new TestFailure("Missing movie / series browse controls");
            await InvokeAsync(shell, all[^2]);
            await Until(() => Posters(shell) >= 6);
            ComboBox? Filter(string name) => Descendants<ComboBox>(shell.Page).FirstOrDefault(c => AutomationProperties.GetName(c) == name);
            await Until(() => Filter("类型筛选") != null && Filter("年份筛选") != null, () => "Movie facets missing.");
            var genre = Filter("类型筛选")!;
            var year = Filter("年份筛选")!;
            if (liveOrigin == null && (genre.Items.Count != 3 || year.Items.Count != 3))
                throw new TestFailure("Filter normalization error.");
            Console.WriteLine($"PASS  Browse facets with {genre.Items.Count - 1} genres and {year.Items.Count - 1} years.");
            await CaptureAsync(shell, "wall");
            if (liveOrigin == null)
            {
                var longName = Descendants<Button>(shell.Page).First(b => AutomationProperties.GetName(b).StartsWith("星海航行日志"));
                var missingArt = FindButtons(shell.Page, "无声的冬至").Single();
                if (!longName.IsVisible || longName.ToolTip != null ||
                    !AutomationProperties.GetName(longName).Contains("信号", StringComparison.Ordinal) ||
                    !missingArt.IsVisible || !Text(missingArt, "无声的冬至") || Descendants<Image>(missingArt).Any(i => i.Source != null))
                    throw new TestFailure("Long title or no-art fallback failed.");
                int standard = settings.PosterWidth;
                settings.PosterWidth = 118;
                shell.Width = 892;
                genre.SelectedIndex = 1;
                await Idle(shell);
                await Until(() => Posters(shell) >= 5);
                await CaptureAsync(shell, "narrow-wall");
                shell.Width = 1290;
                settings.PosterWidth = standard;
                Filter("年份筛选")!.SelectedIndex = 1;
                await Idle(shell);
                if (Filter("类型筛选")!.SelectedIndex != 1 || Filter("年份筛选")!.SelectedIndex != 1)
                    throw new TestFailure("Filter selections did not survive navigation.");
            }
            var previousWall = shell.Page;
            shell.Scroller.ScrollToVerticalOffset(175);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            double previousOffset = shell.Scroller.VerticalOffset;
            var button = Descendants<Button>(shell.Page).First(b => Descendants<Image>(b).Any());
            await InvokeAsync(shell, button);
            Require(shell, "收藏");
            await Until(() => Posters(shell) >= 2);
            if (liveOrigin != null) await ReportLogoAsync(shell, "movie");
            await CaptureAsync(shell, "movie");
            if (liveOrigin == null)
            {
                var versions = Filter("播放版本") ?? throw new TestFailure("Source selector missing.");
                if (versions.Items.Count != 2 || !Text(shell.Page, "4 GB")) throw new TestFailure("Default media facts missing.");
                versions.SelectedIndex = 1;
                await Idle(shell);
                if (!Text(shell.Page, "1 GB") || !Text(shell.Page, "1080") || Text(shell.Page, "4 GB"))
                    throw new TestFailure("Selecting the second version did not update the file information.");
                var moviePage = shell.Page;
                await InvokeAsync(shell, shell.BackButton);
                if (shell.Page != previousWall || Math.Abs(shell.Scroller.VerticalOffset - previousOffset) > 1)
                    throw new TestFailure("Going back lost the existing wall or scroll position.");
                await InvokeAsync(shell, shell.NextButton);
                if (shell.Page != moviePage || Filter("播放版本")?.SelectedIndex != 1)
                    throw new TestFailure("Going forward lost the current media version.");
                await ClickAsync(shell, "刷新");
                if (shell.Page == moviePage) throw new TestFailure("Refresh reused an invalidated page.");
                Console.WriteLine($"PASS  Wall and details restored without rebuilding. Scroll position {previousOffset:F0}. Explicit refresh reloads.");
                await ClickAsync(shell, "全部 8 人");
                await ClickAsync(shell, "查看测试演员 7的作品");
                Require(shell, "3 项");
                await InvokeAsync(shell, shell.BackButton);
                if (FindButtons(shell.Page, "查看测试导演的作品").Single().ToolTip != null)
                    throw new TestFailure("An actor has a redundant action tooltip.");
                await ClickAsync(shell, "查看测试导演的作品");
                Require(shell, "2 项");
                Console.WriteLine("PASS  Cast expansion, fallback by name, filmography by ID and back navigation.");
            }
            await ClickAsync(shell, "首页");
            all = FindButtons(shell.Page, "查看全部").ToList();
            await InvokeAsync(shell, all[^1]);
            var series = Descendants<Button>(shell.Page).First(b => Descendants<Image>(b).Any());
            await InvokeAsync(shell, series);
            Require(shell, "选集");
            await Until(() => Posters(shell) >= 4 && Descendants<Image>(shell.Page).Take(2).All(i => i.Source is BitmapSource),
                () => $"Series art was unavailable, {Posters(shell)} images loaded.");
            if (liveOrigin != null)
            {
                var strip = Descendants<Desktop.Controls.HorizontalShelf>(shell.Page)
                    .FirstOrDefault(s => AutomationProperties.GetName(s) == "本季剧集");
                if (strip == null) throw new TestFailure("No episodes in the live sample.");
                var cards = EpisodeShelfTests.CompactCards(strip);
                if (cards.Length == 0) throw new TestFailure("No episode cards in the live sample.");
                Console.WriteLine($"  Server episode row: {cards.Length} mounted compact cards.");
                var open = cards[0];
                open.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                    PresentationSource.FromVisual(open), Environment.TickCount, System.Windows.Input.Key.Apps)
                { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent });
                await Idle(shell);
                await ReportLogoAsync(shell, "episode");
                await InvokeAsync(shell, shell.BackButton);
                var restored = shell.Page;
                await InvokeAsync(shell, shell.BackButton);
                await InvokeAsync(shell, shell.NextButton);
                if (!ReferenceEquals(restored, shell.Page)) throw new TestFailure("Live series page did not survive navigation.");
            }
            if (liveOrigin != null) await ReportLogoAsync(shell, "series");
            await CaptureAsync(shell, "show");
            if (offline != null) await EpisodeShelfTests.RunAsync(shell, offline);
            Console.WriteLine("PASS  Poster wall, details and seasons.");
            if (layoutOnly) return;
            if (liveOrigin == null)
            {
                await RapidNavigationAsync(shell, stress ? 36 : 3);
                await ClickAsync(shell, "播放历史");
                Require(shell, "还没有播放记录");
                await ClickAsync(shell, "我的收藏");
                Require(shell, "还没有收藏");
                await WatchRacesAsync();
                await LibraryMotionAsync();
                await GlassAsync();
                await SurfaceChecksAsync();
                await LogosAsync();
                await DanmuMotionTests.RunAsync();
                await DesktopInstanceTests.RunAsync();
                await DisplayWatcherTests.RunAsync();
                PlaybackTaskbarTests.Run();
                SourceEditTests.Run();
                await SettingsStoreTests.RunAsync();
                await AccountFlowTests.RunAsync();
                await FolderTests.RunAsync();
                await PikPakAsync();
                await ThumbnailTests.RunAsync();
                await ArtworkTests.RunAsync();
                await PlayerAsync(services, root);
                await InterruptedStreamTests.RunAsync();
                await PlayerControlsTests.RunAsync();
                await SubtitleTranslationAsync();
                await TransportTests.RunAsync();
                await ResizeTests.RunAsync();
                await SmoothScrollTests.RunAsync();
                await AutoSkipTests.RunAsync();
                await PlaybackTelemetryTests.RunAsync();
                await ModalPlayerTests.RunAsync();
                await EpisodeQueueTests.RunAsync();
                await EpisodePreloadTests.RunAsync();
                await TrackPickerTests.RunAsync();
            }
        }
        finally
        {
            shell.Close();
            if (connected != null)
            {
                await connected.LogoutAsync();
                Console.WriteLine("Temporary session logged out.");
            }
            services.Art.Dispose();
            // This per-test temporary root contains only this test's profile, assets and fixtures.
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static async Task BackgroundSearchAsync(MainWindow shell)
    {
        var peer = UIElementAutomationPeer.CreatePeerForElement(shell.SearchField);
        if (peer?.GetPattern(PatternInterface.Value) is not IValueProvider field)
            throw new TestFailure("Search field has no accessible value pattern.");
        const string query = "电影 2026";
        field.SetValue(query);
        await Until(() => shell.Breadcrumb.Text == "搜索结果" && Text(shell.Page, $"“{query}”"),
            () => "Setting the search box without keyboard focus did not search.");
        await InvokeAsync(shell, shell.ClearSearch);
        await Until(() => shell.Breadcrumb.Text == "首页" && Posters(shell) >= 5);
        if (shell.IsActive || shell.SearchField.IsKeyboardFocusWithin || field.Value.Length != 0)
            throw new TestFailure("Background search stole focus or failed to reset.");
        Console.WriteLine("PASS  Accessible background search and clear without keyboard focus.");
    }

    private static async Task RapidNavigationAsync(MainWindow shell, int rounds)
    {
        var retired = new List<WeakReference>();
        var lap = new Stopwatch();
        var times = new List<double>();
        for (int i = 0; i < rounds; i++)
        {
            lap.Restart();
            await ClickAsync(shell, "首页");
            var all = FindButtons(shell.Page, "查看全部").ToList();
            await InvokeAsync(shell, all[i % 2 == 0 ? all.Count - 2 : all.Count - 1]);
            if (i % 4 == 0) shell.Width = shell.Width > 1000 ? 900 : 1290;
            shell.Scroller.ScrollToEnd();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (rounds > 10) retired.Add(new WeakReference(shell.Page.Children.OfType<Desktop.Controls.TilePanel>().First()));
            await ClickAsync(shell, "媒体源");
            times.Add(lap.Elapsed.TotalMilliseconds);
            if (i % 3 == 0) await Task.Delay(16);
        }
        await ClickAsync(shell, "首页");
        await Until(() => Posters(shell) >= 4);
        if (retired.Count > 0)
        {
            // Give transition clocks and deferred WPF unload handlers time to release their targets.
            for (int i = 0; i < 3; i++)
            {
                await Task.Delay(250);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                GC.Collect();
                await Task.Run(GC.WaitForPendingFinalizers);
            }
            int alive = retired.Count(r => r.IsAlive);
            times.Sort();
            Console.WriteLine($"  Wall cycle median {times[times.Count / 2]:N0} ms, p95 {times[(int)((times.Count - 1) * .95)]:N0} ms, retained walls {alive}/{rounds}.");
            if (alive > 2) throw new TestFailure("Repeated navigation retained old poster walls.");
        }
        Console.WriteLine($"PASS  {rounds} rapid home / wall / scroll / leave cycles.");
    }

    private static async Task PlayerAsync(PlayerServices services, string temp)
    {
        string movie = Path.Combine(temp, "片源 & 1.mp4");
        string source = Path.Combine(AppContext.BaseDirectory, "Assets", "HDR10.mp4");
        File.Copy(source, movie);
        await File.WriteAllTextAsync(Path.ChangeExtension(movie, "xml"), """<i><d p="2,1,25,16777215,100,0,1,1">中文弹幕</d></i>""");
        await File.WriteAllTextAsync(Path.ChangeExtension(movie, "srt"), "1\n00:00:00,100 --> 00:00:08,000\n字幕测试\n");
        var player = new PlayerWindow(services, [PlayItem.Direct(movie), PlayItem.Direct(source)], 0)
        {
            Width = 1000,
            Height = 650,
            Left = -20000,
            Top = -20000,
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowActivated = false,
            ShowInTaskbar = false
        };
        player.Show();
        bool closed = false;
        player.Closed += (_, _) => closed = true;
        try
        {
            var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
            await Until(() => ui.Timeline.Value > 1);
            if (ui.Danmaku.Count != 0) throw new TestFailure("Local XML was loaded without an API.");
            if (ui.ErrorButtons.IsVisible || ui.Timeline.Maximum < 15 || ui.Sound.Content?.ToString() != "\uE74F")
                throw new TestFailure("Playback, mute or timeline unavailable.");
            Fire(ui.Toggle);
            await Until(() => (string)ui.Toggle.Content == "\uF5B0");
            Fire(ui.Stats);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            ui.UpdateLayout();
            await Until(() => Text(ui.DrawerItems, "输出色彩") && Text(ui.DrawerItems, "PQ (HDR)"),
                () => "Playback diagnostics failed. " + string.Join(" | ", Descendants<TextBlock>(ui.DrawerItems).Select(t => t.Text)));
            Fire(ui.CloseDrawer);
            Fire(ui.Subtitle);
            await Until(() => Descendants<TextBlock>(ui.DrawerItems).Any(x => x.Text.Contains("外挂", StringComparison.Ordinal) && x.Text != "载入外挂字幕"),
                () => "Subtitle not found. " + string.Join(" | ", Descendants<TextBlock>(ui.DrawerItems).Select(t => t.Text)));
            Fire(ui.CloseDrawer);
            Fire(ui.Next);
            await Until(() => ui.NameLabel.Text.Contains("HDR10", StringComparison.Ordinal) && ui.Timeline.Value > .25 && !ui.Next.IsEnabled);
            Fire(ui.Previous);
            await Until(() => ui.NameLabel.Text.Contains("片源", StringComparison.Ordinal) && ui.Timeline.Value > .1);
            if (ui.Danmaku.Count != 0) throw new TestFailure("Local XML was loaded on queue navigation.");
            if (!services.Settings.History.Any(h => h.ItemId == movie && h.Seconds > 0))
                throw new TestFailure("Local history not saved.");
        }
        finally
        {
            if (!closed) player.Close();
            await Until(() => closed);
        }
        if (Application.Current.Windows.OfType<PlayerOverlay>().Any()) throw new TestFailure("Control surface leaked.");
        Console.WriteLine("PASS  HWND, GPU playback, audio mute, stats, subtitles, ignored local XML, queue, history and teardown.");
    }

    private static int Posters(MainWindow shell) => Descendants<Image>(shell.Page).Count(i => i.Source is BitmapSource);
    private static bool Text(DependencyObject root, string text) =>
        Descendants<TextBlock>(root).Any(t => t.Text.Contains(text, StringComparison.Ordinal));

    private static void Require(MainWindow shell, string text)
    {
        if (!Text(shell.Page, text) && !FindButtons(shell.Page, text).Any())
            throw new TestFailure($"Page does not contain {text}");
    }

    internal static async Task CaptureAsync(Window shell, string name, int settle = 520)
    {
        if (_captures == null) return;
        if (settle > 0) await Task.Delay(settle);
        shell.UpdateLayout();
        int scale = name == "library" ? 2 : 1;
        var bitmap = new RenderTargetBitmap((int)shell.ActualWidth * scale, (int)shell.ActualHeight * scale,
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        // Test dialogs stay transparent to the desktop. Render only their own
        // background and content so the preview has the same contrast as WPF.
        if (shell is Desktop.Controls.Sheet { Content: FrameworkElement content } && OffscreenSheets.Hidden(shell))
        {
            var backdrop = new DrawingVisual();
            using (var dc = backdrop.RenderOpen()) dc.DrawRectangle(shell.Background, null, new Rect(shell.RenderSize));
            bitmap.Render(backdrop);
            bitmap.Render(content);
        }
        else bitmap.Render(shell);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(Path.Combine(_captures, name + ".png"));
        encoder.Save(output);
    }

    internal static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T value) yield return value;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static IEnumerable<Button> FindButtons(DependencyObject root, string name) =>
        Descendants<Button>(root).Where(b => AutomationProperties.GetName(b) == name && b.IsEnabled);

    private static Task ClickAsync(MainWindow shell, string name)
    {
        var button = FindButtons(shell, name).FirstOrDefault(b => b.IsVisible) ?? throw new TestFailure($"Missing visible control {name}");
        return InvokeAsync(shell, button);
    }

    private static void Fire(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task InvokeAsync(MainWindow shell, Button button)
    {
        Fire(button);
        await Idle(shell);
    }

    private static async Task Idle(MainWindow shell)
    {
        await Until(() => shell.Busy.Visibility == Visibility.Collapsed);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        shell.UpdateLayout();
    }

    private static async Task Until(Func<bool> predicate, Func<string>? failure = null)
    {
        var start = Stopwatch.StartNew();
        while (!predicate())
        {
            if (start.Elapsed >= Timeout) throw new TestFailure(failure?.Invoke() ?? "Timed out waiting for the expected UI state.");
            await Task.Delay(50);
        }
    }

    private static string ReadSecret()
    {
        var value = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(true);
            if (key.Key == ConsoleKey.Enter) return value.ToString();
            if (key.Key == ConsoleKey.Backspace && value.Length > 0) value.Length--;
            if (!char.IsControl(key.KeyChar)) value.Append(key.KeyChar);
        }
    }

    private sealed class TestFailure(string message) : Exception(message);
}
