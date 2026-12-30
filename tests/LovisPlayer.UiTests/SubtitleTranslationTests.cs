using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Desktop.Services;
using LovisPlayer.Playback;
using LovisPlayer.Testing;

namespace LovisPlayer.UiTests;

internal static partial class Program
{
    internal sealed class TranslationFixture : HttpMessageHandler
    {
        public int Calls;
        public string Target = "zh-CN";
        public string Translation = "信号是从山那边传来的。";
        public TaskCompletionSource? Block;
        public TaskCompletionSource<(string Dialogue, CancellationToken Token)>? SpeechRequest;
        public bool Fail;
        public bool Cloud;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var block = Block;
            Interlocked.Increment(ref Calls);
            if (request.RequestUri?.AbsoluteUri != "https://translations.invalid/v1/chat/completions" ||
                request.Headers.Authorization?.Parameter != "fixture-key" || request.Headers.Contains("X-Emby-Token"))
                throw new TestFailure("Unexpected translation destination or credentials.");
            var body = await request.Content!.ReadAsStringAsync(ct);
            if (body.Contains("fixture-key") || body.Contains("private-file") || body.Contains("LovisPlayer-translation-"))
                throw new TestFailure("Local metadata or credentials leaked into translation messages.");
            using var envelope = JsonDocument.Parse(body);
            using var prompt = JsonDocument.Parse(envelope.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
            if (!Target.Equals(prompt.RootElement.GetProperty("targetLanguage").GetString(), StringComparison.OrdinalIgnoreCase))
                throw new TestFailure("Default translation language did not follow the WPF window.");
            if (Cloud)
            {
                var data = prompt.RootElement;
                if (data.GetProperty("cues").EnumerateArray().Single().GetProperty("text").GetString() != "海岸字幕" ||
                    data.TryGetProperty("background", out var background) && background.ValueKind != JsonValueKind.Null ||
                    new[] { "refresh-fixture", "offline-account", "fixture.", "cdn.invalid", "sig=", "127.0.0.1", "speech-only" }
                        .Any(value => body.Contains(value, StringComparison.Ordinal)))
                    throw new TestFailure("Cloud translation included private metadata or a speech cue.");
            }
            if (SpeechRequest != null)
            {
                var data = prompt.RootElement;
                if (data.TryGetProperty("background", out var background) && background.ValueKind != JsonValueKind.Null)
                    throw new TestFailure("Speech translation included media metadata.");
                SpeechRequest.TrySetResult((string.Join(" ", data.GetProperty("cues").EnumerateArray()
                    .Select(cue => cue.GetProperty("text").GetString())), ct));
            }
            if (block != null) await block.Task.WaitAsync(ct);
            if (Fail) return new(HttpStatusCode.Unauthorized) { Content = new StringContent("fixture-key") };
            var translations = prompt.RootElement.GetProperty("cues").EnumerateArray().Select(cue =>
                new { id = cue.GetProperty("id").GetInt32(), text = Translation });
            string content = JsonSerializer.Serialize(new { translations });
            return new() { Content = JsonContent.Create(new { choices = new[] { new { message = new { content } } } }) };
        }
    }

    private static MpvPlayer TranslationEngine(PlayerWindow player) => (MpvPlayer)typeof(PlayerWindow)
        .GetProperty("Engine", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(player)!;

    private static async Task CheckExternalPairAsync(MpvPlayer engine, PlaybackTrack source)
    {
        var tracks = engine.Snapshot.Tracks;
        if (tracks.Count(t => t.Type == "sub" && t.Selected) != 2 ||
            !tracks.Any(t => t.Id == source.Id && t is { Type: "sub", External: true, Selected: true, Secondary: false, Translated: false }) ||
            !int.TryParse(await engine.GetAsync("sid"), out int primary) || primary != source.Id ||
            !int.TryParse(await engine.GetAsync("secondary-sid"), out int secondary) ||
            !tracks.Any(t => t.Id == secondary && t is { Type: "sub", Selected: true, Secondary: true, Translated: true }) ||
            await engine.GetAsync("sub-visibility") != "no" || await engine.GetAsync("secondary-sub-visibility") != "yes")
            throw new TestFailure("The external source must stay selected and hidden with only the bilingual track visible.");
    }

    private static async Task SubtitleTranslationAsync()
    {
        var root = Directory.CreateTempSubdirectory("LovisPlayer-translation-");
        try
        {
            var fixture = new TranslationFixture();
            using var app = new PlayerServices(root.FullName, new HttpClient(new LibraryHandler()), translationHttp: new(fixture));
            app.Settings.KeepHistory = app.Settings.ReportProgress = app.Settings.Danmaku.Enabled = false;
            app.Settings.Player = new() { Mute = true, Resume = false, PlainTextAss = true, SecondarySubtitlePosition = 8 };
            await TranslationSettingsAsync(app);
            var saved = new SettingsStore(root.FullName).Value.SubtitleTranslation;
            if (saved is not { Configured: true, ApiKey: "fixture-key", TargetLanguage: "" } || fixture.Calls != 1 ||
                Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(root.FullName, "profile.bin"))).Contains("fixture-key"))
                throw new TestFailure("Credential storage or translation test failed.");
            var first = Path.Combine(root.FullName, "private-file-01.mp4");
            var next = Path.Combine(root.FullName, "private-file-02.mp4");
            File.Copy(_captures == null ? Path.Combine(AppContext.BaseDirectory, "Assets", "HDR10.mp4") :
                await VideoGlassTests.PreviewMovieAsync(root.FullName, "crop=1280:720"), first);
            File.Copy(first, next);
            var english = Path.Combine(root.FullName, "English.srt");
            var other = Path.Combine(root.FullName, "Français.vtt");
            await File.WriteAllTextAsync(english, "1\n00:00:00,000 --> 00:00:15,950\nThe signal is coming from beyond the ridge.\n\n");
            await File.WriteAllTextAsync(other, "WEBVTT\n\n00:00:00.000 --> 00:00:15.950\nLe signal vient de l’autre côté de la crête.\n\n");
            var queue = new[] { new PlayItem("潮汐以外", first) { Subtitles = [english, other] }, PlayItem.Direct(next) with { Subtitles = [english] } };
            var player = new PlayerWindow(app, queue, 0)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Top = -24000,
                Left = -24000,
                Width = 1140,
                Height = 724,
                ShowInTaskbar = false,
                ShowActivated = false
            };
            bool closed = false;
            player.Closed += (_, _) => closed = true;
            player.Show();
            try
            {
                var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
                var engine = TranslationEngine(player);
                T Control<T>(string name) where T : FrameworkElement => Descendants<T>(ui.DrawerItems)
                    .SingleOrDefault(c => AutomationProperties.GetName(c) == name) ?? throw new TestFailure("Missing " + name);
                bool Active() => player.State.Tracks.Any(t => t.Selected && t.Translated && t.Secondary);
                void Enable(bool value) => Control<CheckBox>("在线字幕翻译").IsChecked = value;
                string ReadStatus() => Control<TextBlock>("翻译状态").Text;
                Task Ready(string message) => Until(() => Text(ui.DrawerItems, message), () => $"Waiting for {message}. {ReadStatus()}");
                await Until(() => player.State.Position > .2 && player.State.Tracks.Count(t => t.Type == "sub") == 2 &&
                    player.State.Tracks.Any(t => t.Selected && t.Title == "English"));
                Fire(ui.Toggle);
                await Until(() => player.State.Paused);
                Fire(ui.Subtitle);
                await CaptureAsync(ui, "translation-before");
                var before = player.State;
                var source = before.Tracks.Single(t => t.Type == "sub" && t.Selected && !t.Secondary);
                var sourcePosition = await engine.GetAsync("sub-pos");
                var secondaryPosition = await engine.GetAsync("secondary-sub-pos");
                fixture.Block = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Enable(true);
                await Until(() => fixture.Calls == 2, ReadStatus);
                if (player.State.Tracks.Any(t => t.Translated) || await engine.GetAsync("sid") != "1" ||
                    await engine.GetAsync("sub-visibility") != "yes") throw new TestFailure("Source changed before translation finished.");
                await CaptureAsync(ui, "translation-progress");
                fixture.Block.SetResult();
                fixture.Block = null;
                await Ready("翻译完成并已缓存");
                await CheckExternalPairAsync(engine, source);
                if (!Active() || !player.State.Tracks.Any(t => t.Title == "English" && t.Selected && !t.Secondary && !t.Translated) ||
                    !player.State.Paused || before.Position != player.State.Position || before.LoadId != player.State.LoadId)
                    throw new TestFailure("Translation did not switch seamlessly.");
                await CaptureAsync(ui, "translation-ready");
                if (_captures is { } captures)
                {
                    await engine.SetAsync("screenshot-format", "png");
                    await engine.SetAsync("screenshot-high-bit-depth", "no");
                    await engine.SetAsync("screenshot-png-compression", "6");
                    async Task CheckFrame(string name, string mode)
                    {
                        string path = Path.Combine(captures, "translation-" + name + ".png");
                        await engine.CommandAsync("screenshot-to-file", path, mode);
                        await Task.Run(() => CheckBilingualFrame(path));
                    }
                    await CheckFrame("video", "subtitles");
                    await CheckFrame("letterbox", "window");
                    // Render libmpv's subtitle glyphs and the WPF drawer at the same pixel density.
                    const int scale = 2;
                    var dpi = VisualTreeHelper.GetDpi(player);
                    player.Width = 1440 * scale / dpi.DpiScaleX;
                    player.Height = 810 * scale / dpi.DpiScaleY;
                    Control<Slider>("双语字幕位置").Value = 84;
                    Control<Slider>("字幕缩放").Value = .85;
                    await Task.Delay(500);
                    var window = Path.Combine(captures, "translation-full.png");
                    await engine.CommandAsync("screenshot-to-file", window, "window");
                    await Task.Run(() => CheckBilingualFrame(window));
                    player.Width = 1440;
                    player.Height = 810;
                    await Task.Delay(500);
                    using (var stream = File.OpenRead(window))
                    {
                        var bitmap = BitmapFrame.Create(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
                        VideoGlassTests.SavePreview(bitmap, ui, captures, "translation-drawer", scale);
                    }
                    player.Width = 900;
                    player.Height = 880;
                    Control<Slider>("字幕缩放").Value = 1.5;
                    await Task.Delay(400);
                    await CheckFrame("large", "window");
                }
                Control<Slider>("双语字幕位置").Value = 78;
                Control<Slider>("字幕延迟").Value = .1;
                Control<Slider>("字幕缩放").Value = 1.3;
                if (sourcePosition == null || await engine.GetAsync("sub-pos") != sourcePosition ||
                    !double.TryParse(await engine.GetAsync("secondary-sub-pos"), CultureInfo.InvariantCulture, out double position) ||
                    position != 78 ||
                    await engine.GetAsync("sub-delay") != await engine.GetAsync("secondary-sub-delay") ||
                    await engine.GetAsync("sub-scale") != await engine.GetAsync("secondary-sub-scale"))
                    throw new TestFailure("Bilingual placement, scale or delay diverged.");
                var cache = Directory.GetFiles(Path.Combine(root.FullName, "translations")).Single();
                var firstResult = File.ReadAllBytes(cache);
                if (Encoding.UTF8.GetString(firstResult).Contains("ridge")) throw new TestFailure("Unprotected subtitle cache.");
                fixture.Fail = true;
                Fire(Control<Button>("刷新翻译"));
                await Ready("401");
                await CheckExternalPairAsync(engine, source);
                if (!Active() || ReadStatus().Contains("fixture-key") || !File.ReadAllBytes(cache).SequenceEqual(firstResult))
                    throw new TestFailure("Failed refresh damaged last result or exposed a key.");
                fixture.Fail = false;
                fixture.Translation = "信号来自山脊的另一边。";
                Fire(Control<Button>("刷新翻译"));
                await Ready("译文已刷新");
                await CheckExternalPairAsync(engine, source);
                if (fixture.Calls != 4 || firstResult.SequenceEqual(File.ReadAllBytes(cache)) ||
                    player.State.Tracks.Count(t => t.Type == "sub") != 3) throw new TestFailure("Refresh did not replace exactly one track.");
                Enable(false);
                await Until(() => !Active() && Text(ui.DrawerItems, "主字幕位置"));
                if (player.State.Tracks.Any(t => t.Translated) || await engine.GetAsync("sid") != "1" ||
                    await engine.GetAsync("sub-visibility") != "yes" || await engine.GetAsync("sub-ass-override") != "strip" ||
                    await engine.GetAsync("sub-pos") != sourcePosition || await engine.GetAsync("secondary-sub-pos") != secondaryPosition ||
                    await engine.GetAsync("secondary-sid") != "no")
                    throw new TestFailure("Original subtitle settings were not restored.");
                app.Settings.SubtitleTranslation = new() { Endpoint = "https://new-provider.invalid/v1", Model = "changed" };
                Enable(true);
                await Ready("已使用本地译文");
                await CheckExternalPairAsync(engine, source);
                if (fixture.Calls != 4 || !Active()) throw new TestFailure("Cache hit contacted model.");
                app.Settings.SubtitleTranslation = saved;
                var otherTrack = player.State.Tracks.Single(t => t.Title == "Français");
                Fire(Control<Button>(otherTrack.Label));
                await Until(() => !Active() && player.State.Tracks.Any(t => t.Title == "Français" && t.Selected));
                Fire(ui.Subtitle);
                fixture.Block = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Enable(true);
                await Until(() => fixture.Calls == 5, ReadStatus);
                Fire(ui.Next);
                await Until(() => player.State.LoadId != before.LoadId && player.State.Started && player.State.Tracks.Any(t => t.Title == "English"));
                fixture.Block.SetResult();
                fixture.Block = null;
                Fire(ui.Subtitle);
                await Task.Delay(200);
                if (Active() || fixture.Calls != 5 || Directory.GetFiles(Path.GetDirectoryName(cache)!).Length != 1)
                    throw new TestFailure("Canceled job activated or published after an episode switch.");
                Enable(true);
                await Ready("翻译完成并已缓存");
                if (fixture.Calls != 6 || Directory.GetFiles(Path.GetDirectoryName(cache)!).Length != 2)
                    throw new TestFailure("Different episodes shared a cached translation.");
                Enable(false);
                await Until(() => !Active() && Text(ui.DrawerItems, "主字幕位置"));
                fixture.Target = "ja";
                fixture.Translation = "あの日の双子には手を焼いた。";
                app.Settings.SubtitleTranslation = new() { Endpoint = saved.Endpoint, ApiKey = saved.ApiKey, TargetLanguage = "ja" };
                Enable(true);
                await Ready("翻译完成并已缓存");
                if (fixture.Calls != 7 || !ReadStatus().Contains("日本語") || Directory.GetFiles(Path.GetDirectoryName(cache)!).Length != 3)
                    throw new TestFailure("Target languages shared the same cached translation.");
                Enable(false);
                await Until(() => !Active() && Text(ui.DrawerItems, "主字幕位置"));
                app.Settings.SubtitleTranslation = saved;
                fixture.Target = "zh-CN";
                Enable(true);
                await Ready("已使用本地译文");
                if (fixture.Calls != 7 || !ReadStatus().Contains("简体中文"))
                    throw new TestFailure("Returning to an existing language contacted the model.");
                Enable(false);
                await Until(() => !Active() && Text(ui.DrawerItems, "主字幕位置"));
                foreach (string file in Directory.GetFiles(Path.GetDirectoryName(cache)!))
                    File.WriteAllBytes(file, [1, 2, 3]);
                Enable(true);
                await Ready("本地译文损坏");
                if (fixture.Calls != 7 || Active()) throw new TestFailure("Corrupt cache silently re-sent dialogue.");
                fixture.Translation = "信号来自山的另一侧。";
                Fire(Control<Button>("刷新翻译"));
                await Ready("译文已刷新");
                if (fixture.Calls != 8 || !Active()) throw new TestFailure("Manual cache repair failed.");
                string repaired = Directory.GetFiles(Path.GetDirectoryName(cache)!).Single(file => new FileInfo(file).Length > 3);
                var good = File.ReadAllBytes(repaired);
                fixture.Block = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Fire(Control<Button>("刷新翻译"));
                await Until(() => fixture.Calls == 9, ReadStatus);
                Fire(Control<Button>("取消刷新"));
                fixture.Block.SetResult();
                fixture.Block = null;
                if (!Active() || !File.ReadAllBytes(repaired).SequenceEqual(good))
                    throw new TestFailure("Canceling a refresh removed the active translation.");
                using (File.OpenRead(repaired))
                {
                    // Simulate a cache file temporarily locked against replacement on Windows.
                    fixture.Translation = "那天很难。";
                    Fire(Control<Button>("刷新翻译"));
                    await Ready("本地缓存写入失败");
                    if (!Active() || !File.ReadAllBytes(repaired).SequenceEqual(good) ||
                        Directory.GetFiles(Path.GetDirectoryName(cache)!).Length != 3)
                        throw new TestFailure("Cache write failure lost a valid result or orphaned a temporary file.");
                }
            }
            finally
            {
                if (!closed) player.Close();
                await Until(() => closed);
            }
            Console.WriteLine("PASS  Translation settings, native playback, protected cache, refresh failure, switch and cancellation.");
            await CloudTranslationAsync(root.FullName);
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class SidecarHandler(byte[] movie) : DelegatingHandler(new PikPakFixture(movie))
    {
        public volatile bool Missing;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Missing && request.RequestUri?.AbsolutePath == "/api/v1/files/subtitle/links"
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)) : base.SendAsync(request, ct);
    }

    private static async Task CloudTranslationAsync(string profile)
    {
        var cloud = new SidecarHandler(await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "HDR10.mp4")));
        var model = new TranslationFixture { Cloud = true };
        using var http = new HttpClient(cloud);
        using var app = new PlayerServices(profile, http, translationHttp: new(model)) { CreateRelay = () => new MediaRelay(http) };
        app.Settings.Player = new() { Mute = true, Resume = false };
        app.Settings.Danmaku.Enabled = false;
        var drive = new LibrarySource
        {
            Kind = SourceKind.PikPak,
            Address = "https://pikpak.ai/",
            UserId = PikPakFixture.Subject,
            Secret = PikPakFixture.FirstRefresh
        };
        var folder = (await app.Files.BrowseAsync(drive)).Single();
        var entry = (await app.Files.BrowseAsync(drive, folder.Path)).Single(e => e.Subtitles.Count == 1);
        var item = PlayItem.FromEntry(drive, entry);
        var player = new PlayerWindow(app, [item, item], 0)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Top = -24000,
            Left = -24000,
            Width = 1140,
            Height = 724,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        bool closed = false;
        player.Closed += (_, _) => closed = true;
        player.Show();
        try
        {
            var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
            CheckBox Translation() => Descendants<CheckBox>(ui.DrawerItems)
                .Single(c => AutomationProperties.GetName(c) == "在线字幕翻译");
            CheckBox SpeechTranslation() => Descendants<CheckBox>(ui.DrawerItems)
                .Single(c => AutomationProperties.GetName(c) == "实时字幕翻译");
            await Until(() => player.State.Started && player.State.Tracks.Any(t => t is { Type: "sub", Selected: true, External: true }));
            var source = player.State.Tracks.Single(t => t.Type == "sub" && t.Selected && !t.Secondary);
            Fire(ui.Toggle);
            await Until(() => player.State.Paused);
            Fire(ui.Subtitle);
            if (model.Calls != 0 || Translation().IsChecked != false) throw new TestFailure("Cloud playback started a translation.");

            // Exercise the real WPF caption layer without a microphone, downloaded model or network provider.
            void ShowSpeech() => typeof(PlayerWindow).GetMethod("ShowSpeech",
                BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(player, ["speech-only"]);
            ShowSpeech();
            var speech = Descendants<TextBlock>(ui.LayerRoot).Single(t => AutomationProperties.GetName(t) == "实时字幕文本");
            Translation().IsChecked = true;
            // Buffered sidecars follow playback. A successful window stays active until the item changes.
            string Status() => Descendants<TextBlock>(ui.DrawerItems)
                .Single(t => AutomationProperties.GetName(t) == "翻译状态").Text;
            await Until(() => Status().Contains("已翻译 · 跟随播放", StringComparison.Ordinal) &&
                player.State.Tracks.Any(t => t.Selected && t.Translated && t.Secondary),
                () => $"Buffered PikPak subtitle did not appear. Requests: {model.Calls}. {Status()}");
            Fire(FindButtons(ui.DrawerItems, "实时字幕").Single());
            if (!SpeechTranslation().IsEnabled || SpeechTranslation().IsChecked != false)
                throw new TestFailure("Translating a sidecar also opted in to speech translation.");
            Fire(FindButtons(ui.DrawerItems, "返回字幕").Single());
            await CheckExternalPairAsync(TranslationEngine(player), source);
            if (!speech.IsVisible || speech.Text != "speech-only" || model.Calls != 1 || !player.State.Paused)
                throw new TestFailure("Speech and translated PikPak subtitle tracks interfered.");
            Fire(FindButtons(ui.DrawerItems, "实时字幕").Single());
            SpeechTranslation().IsChecked = true;
            if (SpeechTranslation().IsChecked != true) throw new TestFailure("Cannot opt in before recognition starts.");
            ShowSpeech();

            // The same item now lacks its sidecar. Neither the previous pair nor the local cache may stand in for it.
            cloud.Missing = true;
            var previous = player.State.LoadId;
            Fire(ui.Next);
            await Until(() => player.State.LoadId != previous && player.State.Position > .1 &&
                ui.MessageLabel.Text.Contains("有外挂字幕无法读取"));
            Fire(ui.Subtitle);
            if (speech.IsVisible || Translation().IsEnabled || model.Calls != 1 || player.State.Tracks.Any(t => t.Type == "sub"))
                throw new TestFailure("A missing cloud subtitle reused previous speech, translation or source.");
            Fire(FindButtons(ui.DrawerItems, "实时字幕").Single());
            if (SpeechTranslation().IsChecked != false) throw new TestFailure("Speech translation opt-in survived an item change.");
        }
        finally
        {
            if (!closed) player.Close();
            await Until(() => closed);
        }
        Console.WriteLine("PASS  PikPak subtitle relay, private translation, independent speech layer and missing sidecar recovery.");
    }

    // Only for the known, dark Horizon fixture. Inspect the decoded movie, never the desktop.
    private static void CheckBilingualFrame(string path)
    {
        using var stream = File.OpenRead(path);
        var image = BitmapFrame.Create(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
        var frame = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        int width = frame.PixelWidth, height = frame.PixelHeight;
        byte[] pixels = new byte[width * height * 4];
        frame.CopyPixels(pixels, width * 4, 0);
        int top = height, bottom = -1, source = height, end = -1;
        for (int y = height / 3; y < height; y++)
        {
            int white = 0, yellow = 0;
            for (int x = 0, p = y * width * 4; x < width; x++, p += 4)
            {
                if (pixels[p + 2] <= 220 || pixels[p + 1] <= 215) continue;
                if (pixels[p] > 220) white++;
                else if (pixels[p] < 95) yellow++;
                else continue;
                if (x < 2 || x >= width - 2)
                    throw new TestFailure("A bilingual caption was clipped at the edge.");
            }
            if (white > 10) { top = Math.Min(top, y); bottom = y; }
            if (yellow > 10) { source = Math.Min(source, y); end = y; }
        }
        if (top >= bottom || source >= end || source <= bottom || source - bottom > height * .05)
            throw new TestFailure($"Invalid subtitle rows at {width}×{height}: {top}–{bottom}, {source}–{end}.");
        Console.WriteLine($"PASS  {width}×{height} · translation {top}–{bottom}, original {source}–{end}.");
    }

    private static async Task TranslationSettingsAsync(PlayerServices app)
    {
        var shell = new MainWindow(app)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -24000,
            Top = -24000,
            ShowActivated = false,
            ShowInTaskbar = false,
            Width = 1290,
            Height = 850
        };
        shell.Show();
        try
        {
            await Idle(shell);
            await ClickAsync(shell, "设置");
            await ClickAsync(shell, "音轨与字幕");
            await CaptureAsync(shell, "translation-settings");
            using var sheets = new OffscreenSheets();
            var exercise = shell.Dispatcher.InvokeAsync(async () =>
            {
                var dialog = shell.OwnedWindows.OfType<Sheet>().Single();
                try
                {
                    if (!OffscreenSheets.Hidden(dialog)) throw new TestFailure("Translation dialog is on the desktop.");
                    var language = Descendants<ComboBox>(dialog).Single(c => AutomationProperties.GetName(c) == "目标语言");
                    if (language.SelectedIndex != 0 || !language.Text.Contains("简体中文"))
                        throw new TestFailure("Wrong default UI language.");
                    dialog.Opacity = 1;
                    await CaptureAsync(dialog, "translation-api");
                    Descendants<TextBox>(dialog).Single(t => AutomationProperties.GetName(t) == "翻译接口地址").Text = "https://translations.invalid/v1";
                    Descendants<PasswordBox>(dialog).Single().Password = "fixture-key";
                    Fire(FindButtons(dialog, "测试翻译").Single());
                    await Until(() => Text(dialog, "测试成功"));
                    Fire(FindButtons(dialog, "保存").Single());
                }
                finally { if (dialog.IsVisible) dialog.Close(); }
            }, DispatcherPriority.ApplicationIdle);
            await ClickAsync(shell, "配置翻译");
            await exercise.Task.Unwrap();
            await LanTranslationSettingsAsync(shell, Path.Combine(app.Store.DirectoryPath, "lan"), app.Settings.SubtitleTranslation);
        }
        finally { shell.Close(); }
    }

    private sealed class LanTranslationFixture : HttpMessageHandler
    {
        internal const string Endpoint = "http://192.168.1.20:11434/v1";
        internal const string Model = "local-chat";
        internal int Requests;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            if (request.Headers.Contains("Authorization") || request.Headers.Contains("X-Emby-Token"))
                throw new TestFailure("Unexpected credentials sent to the private translation service.");
            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsoluteUri == Endpoint + "/models")
                return new() { Content = JsonContent.Create(new { data = new[] { new { id = Model } } }) };
            if (request.Method != HttpMethod.Post || request.RequestUri?.AbsoluteUri != Endpoint + "/chat/completions")
                throw new TestFailure("Unexpected private translation request.");
            string body = await request.Content!.ReadAsStringAsync(ct);
            using var chat = JsonDocument.Parse(body);
            if (chat.RootElement.GetProperty("model").GetString() != Model || body.Contains("fixture-key"))
                throw new TestFailure("Private translation reused the cloud model or key.");
            const string content = """{"translations":[{"id":1,"text":"中午在车站见。"}]}""";
            return new() { Content = JsonContent.Create(new { choices = new[] { new { message = new { content } } } }) };
        }
    }

    private static async Task LanTranslationSettingsAsync(MainWindow owner, string path, SubtitleTranslationOptions cloud)
    {
        var fixture = new LanTranslationFixture();
        using var app = new PlayerServices(path, new HttpClient(new LibraryHandler()), translationHttp: new(fixture));
        app.Settings.SubtitleTranslation = cloud;
        var dialog = SubtitleTranslationDialog.Create(owner, app);
        var exercise = owner.Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                var password = Descendants<PasswordBox>(dialog).Single();
                if (password.Password != "fixture-key") throw new TestFailure("Missing prior translation credential.");
                Descendants<TextBox>(dialog).Single(t => AutomationProperties.GetName(t) == "翻译接口地址").Text =
                    LanTranslationFixture.Endpoint;
                var load = FindButtons(dialog, "获取列表").Single();
                Fire(load);
                await Until(() => load.IsEnabled);
                if (password.Password.Length != 0 || !Text(dialog, "HTTP 会明文传输"))
                    throw new TestFailure("Changing to LAN HTTP must clear the prior key and explain plaintext transport.");
                var models = Descendants<ComboBox>(dialog).Single(c => AutomationProperties.GetName(c) == "模型列表");
                if (!models.Items.Contains(LanTranslationFixture.Model) || fixture.Requests != 1)
                    throw new TestFailure("Unable to fetch models over private HTTP without a key.");
                models.SelectedItem = LanTranslationFixture.Model;
                dialog.Opacity = 1;
                await CaptureAsync(dialog, "translation-lan");
                Fire(FindButtons(dialog, "测试翻译").Single());
                await Until(() => dialog.Body.IsEnabled);
                if (!Text(dialog, "测试成功") || fixture.Requests != 2)
                    throw new TestFailure("Unable to test private HTTP translation.");
                Fire(FindButtons(dialog, "保存").Single());
            }
            finally { if (dialog.IsVisible) dialog.Close(); }
        }, DispatcherPriority.ApplicationIdle);
        bool saved = dialog.ShowDialog() == true;
        await exercise.Task.Unwrap();
        if (!saved || new SettingsStore(path).Value.SubtitleTranslation is not
            { Endpoint: LanTranslationFixture.Endpoint, Model: LanTranslationFixture.Model, ApiKey: "" })
            throw new TestFailure("Private translation settings did not survive reload without the cloud key.");
        Console.WriteLine("PASS  Private HTTP translation, key isolation, model selection, test and save.");
    }
}
