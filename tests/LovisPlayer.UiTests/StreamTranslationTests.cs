using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Desktop.Services;
using LovisPlayer.Playback;

namespace LovisPlayer.UiTests;

internal static partial class Program
{
    // This is a pass-through counter, with no synthetic responses or response logging.
    private sealed class LiveCalls(int limit) : DelegatingHandler(new SocketsHttpHandler
    {
        UseCookies = false,
        AllowAutoRedirect = false
    })
    {
        public int Sent, Peak;
        private int _running;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri?.AbsoluteUri != SubtitleTranslationOptions.OpenAiBase + "/chat/completions" ||
                Interlocked.Increment(ref Sent) > limit) throw new TestFailure("Unexpected destination or live call limit.");
            int active = Interlocked.Increment(ref _running);
            Peak = Math.Max(active, Peak);
            try
            {
                var response = await base.SendAsync(request, token);
                Console.WriteLine($"  Chat HTTP {(int)response.StatusCode}, concurrent at dispatch {active}.");
                return response;
            }
            finally { Interlocked.Decrement(ref _running); }
        }
    }

    // Opt-in only. A remote URL enters via stdin and is never written to the console.
    private static async Task StreamTranslationAsync(string? url, int sid, int at, string mode, string? speechModel = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || sid < 1 || at < 0 ||
            mode is not ("--cache-limit" or "--separation-end") && !SubtitleTranslationOptions.HasOpenAiKey)
            throw new TestFailure("A remote input and, for translation, OPENAI_API_KEY are required.");
        bool sidecar = mode == "--sidecar";
        bool separation = mode is "--separation" or "--separation-seek" or "--separation-full" or "--separation-end";
        var root = Directory.CreateTempSubdirectory("LovisPlayer-stream-");
        try
        {
            int limit = mode switch
            {
                "--separation-full" => 55,
                "--separation-seek" => 22,
                "--buffer-compare" or "--steady" or "--wide-buffer" or "--separation" => 14,
                "--speech-ahead" => 9,
                _ => 7
            };
            var calls = new LiveCalls(limit);
            using var app = new PlayerServices(root.FullName, translationHttp: new(calls));
            app.Settings.Player = new() { Mute = true, Volume = 0, Resume = false, AutoNext = false, DiskCache = false };
            if (mode == "--cache-limit") app.Settings.Player.BufferMb = at;
            else if (separation) app.Settings.Player.BufferMb = 8192;
            // Keep the wide-buffer comparison within its fixed live request budget.
            else if (mode == "--wide-buffer") app.Settings.Player.BufferMb = 256;
            else app.Settings.Player.BufferMb = mode == "--speech-ahead" ? 64 : 32;
            app.Settings.KeepHistory = app.Settings.ReportProgress = app.Settings.Danmaku.Enabled = false;
            app.Settings.SubtitleTranslation = new()
            {
                Endpoint = SubtitleTranslationOptions.OpenAiBase,
                TargetLanguage = "zh-CN",
                Concurrency = separation && mode != "--separation-full" ? 1 : 3,
                IncludeContext = false
            };
            PlayItem item = new("Remote subtitles", url);
            if (mode is "--emby" or "--emby-audio")
            {
                // Opt-in only. Read a single pre-authorized server, device and episode via stdin.
                // Do not sign in, persist the source, report position or send artwork/metadata to the AI.
                var server = System.Text.Json.JsonSerializer.Deserialize<LibrarySource>(Console.ReadLine() ?? "");
                if (server is not { Kind: SourceKind.Emby, Secret.Length: > 0 } || server.Address != url)
                    throw new TestFailure("Expected one authorized Emby source.");
                app.Settings.DeviceId = Console.ReadLine() ?? throw new TestFailure("Device required.");
                string id = Console.ReadLine() ?? throw new TestFailure("Media selection required.");
                item = new("Emby source", id, server);
                app.Settings.Player.SubtitlePosition = 100;
            }
            var player = new PlayerWindow(app, [item with { IsTest = true }], 0)
            {
                Width = 1080,
                Height = 702,
                ShowActivated = false,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000
            };
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.Closed += (_, _) => closed.TrySetResult();
            var started = Stopwatch.StartNew();
            player.Show();
            try
            {
                var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
                T Control<T>(string name) where T : FrameworkElement => Descendants<T>(ui.DrawerItems)
                    .Single(t => AutomationProperties.GetName(t) == name);
                void Enable(bool value) => Control<CheckBox>("在线字幕翻译").IsChecked = value;
                string Status() => Control<TextBlock>("翻译状态").Text;
                bool Active() => player.State.Tracks.Any(t => t.Translated && t.Selected);
                async Task Wait(Func<bool> ready, string stage)
                {
                    var elapsed = Stopwatch.StartNew();
                    while (!ready())
                    {
                        if (ui.ErrorButtons.IsVisible || elapsed.Elapsed.TotalSeconds > 65 || closed.Task.IsCompleted)
                            throw new TestFailure("Remote stream failed at " + stage);
                        await Task.Delay(40);
                    }
                }
                await Wait(() => player.State.Started && (mode == "--cache-limit" ||
                    player.State.Tracks.Any(t => t.Type == "sub" && t.Id == sid)), "playback");
                var engine = (MpvPlayer)typeof(PlayerWindow).GetProperty("Engine", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(player)!;
                await engine.SetAsync("pause", "yes");
                if (mode == "--cache-limit")
                {
                    await MeasureCacheLimitAsync(engine, at);
                    return;
                }
                if (separation)
                {
                    // Keep the actual 8 GiB byte limit, but constrain *this test's* time
                    // span to avoid fetching and translating the remainder of the episode.
                    if (await engine.GetAsync("demuxer-max-bytes") != "8589934592")
                        throw new TestFailure("Expected the native 8192 MiB video budget.");
                    if (mode != "--separation-end") await engine.SetAsync("cache-secs", "430");
                }
                if (sidecar)
                {
                    // Exercise the full-track reader using only actual dialogue from this
                    // stream. No test file, invented cues or fake translation endpoint.
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                    var cues = await SubtitleReader.ReadWindowAsync(url, sid, deadline.Token, null, at, 65);
                    static string Srt(int ms) => TimeSpan.FromMilliseconds(ms).ToString(@"hh\:mm\:ss\,fff");
                    string subtitle = string.Join("\n\n", cues.Select((c, i) =>
                        $"{i + 1}\n{Srt(c.StartMs)} --> {Srt(c.EndMs)}\n{c.Text}")) + "\n\n";
                    var single = cues.First(c => !c.Text.Contains('\n') && c.Text.Length < 42 && c.EndMs - c.StartMs > 1400);
                    at = (single.StartMs + single.EndMs) / 2000;
                    await engine.CommandAsync("sub-add", "memory://" + subtitle, "select", "Network text");
                    await Wait(() => player.State.Tracks.Any(t => t.External && t.Title == "Network text"), "stream sidecar");
                    sid = player.State.Tracks.Single(t => t.Type == "sub" && t.External && t.Title == "Network text").Id;
                    Console.WriteLine($"  Network text track has {cues.Length} cues. Single-line source selected.");
                }
                await engine.SetAsync("sid", sid.ToString());
                if (mode == "--buffer-compare")
                {
                    await Wait(() => player.State.Paused && player.State.Tracks.Any(t =>
                        t.Id == sid && t.Type == "sub" && t.Selected), "source selection");
                    player.Reveal();
                    Fire(ui.Subtitle);
                    var session = (MediaSession)typeof(PlayerWindow).GetField("_session",
                        BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(player)!;
                    const long mib = 1024 * 1024;
                    foreach (var (pos, translate) in new[] { (at, false), (at + 300, true), (at, true), (at + 300, false) })
                    {
                        long bytes = session.Received ?? throw new TestFailure("Missing relay counter.");
                        long restart = player.State.RestartCount;
                        var timer = Stopwatch.StartNew();
                        await engine.CommandAsync("seek", pos.ToString(), "absolute+exact");
                        await Wait(() => player.State.RestartCount > restart && !player.State.Seeking &&
                            Math.Abs(player.State.Position - pos) < .2, "measurement seek");
                        double ready = timer.Elapsed.TotalSeconds;
                        if (translate) Enable(true);
                        await Wait(() => session.Received >= bytes + 24 * mib, "24 MiB of network data");
                        double seconds = timer.Elapsed.TotalSeconds;
                        long received = session.Received!.Value - bytes;
                        await Wait(() => player.State.Cache.Bytes >= 30 * mib, "30 MiB demuxer buffer");
                        double buffered = timer.Elapsed.TotalSeconds;
                        if (translate) await Wait(() => Active() && Status().Contains("已翻译"), "active translation");
                        Console.WriteLine($"  at={pos} translation={translate} seek={ready:F2}s rate={received / seconds / mib:F2}MiB/s " +
                            $"to30MiB={buffered:F2}s restarts={player.State.RestartCount - restart} requests={calls.Sent}");
                        if (translate)
                        {
                            Enable(false);
                            await Wait(() => !Active(), "disable between measurements");
                        }
                    }
                    Console.WriteLine("PASS  Paired live playback buffer measurements.");
                    return;
                }
                await engine.CommandAsync("seek", at.ToString(), "absolute+exact");
                await Wait(() => player.State.Paused && !player.State.Seeking && Math.Abs(player.State.Position - at) < .2 &&
                    player.State.Tracks.Any(t => t.Id == sid && t.Type == "sub" && t.Selected), "subtitle selection");
                Console.WriteLine($"  Remote subtitle {sid}, paused at {at}s, duration {player.State.Duration:F1}s.");
                if (mode == "--emby")
                {
                    var original = await engine.GetAsync("sub-text/ass-full");
                    var selected = player.State.Tracks.Single(t => t.Type == "sub" && t.Id == sid);
                    bool top = original?.Contains(@"\an8", StringComparison.Ordinal) == true;
                    Console.WriteLine($"  Stream index {selected.FfmpegIndex}, external {selected.External}, authored top alignment {top}.");
                    var observed = await engine.ReadDecodedSubtitlesAsync(player.State.LoadId, sid, CancellationToken.None);
                    Console.WriteLine($"  Already decoded {observed.Length} subtitle cues. Range {observed.FirstOrDefault()?.StartMs} - {observed.LastOrDefault()?.EndMs} ms.");
                }
                async Task<double> StableBuffer()
                {
                    double lastEnd = 0;
                    var stable = Stopwatch.StartNew();
                    await Wait(() =>
                    {
                        double end = player.State.Cache.BufferedUntil(player.State.Position, player.State.Duration) ?? 0;
                        if (Math.Abs(lastEnd - end) > .001) stable.Restart();
                        lastEnd = end;
                        return end > player.State.Position + 10 && stable.Elapsed.TotalSeconds >= 1;
                    }, "stable paused buffer");
                    Console.WriteLine($"  Paused buffer to {lastEnd:F2}s, {player.State.Cache.Bytes / 1048576} MiB.");
                    return lastEnd;
                }
                player.Reveal();
                Fire(ui.Subtitle);
                if (mode == "--separation-end")
                {
                    await CheckSeparationAsync(player, ui, engine, calls, sid, at, mode, app.Log, started);
                    return;
                }
                if (mode == "--steady") await CheckDrawerGlassAsync(player, ui, engine);
                if (speechModel != null)
                {
                    var models = Directory.CreateDirectory(Path.Combine(root.FullName, "speech-models"));
                    File.Copy(speechModel, Path.Combine(models.FullName, "ggml-tiny.bin"));
                    if (separation)
                    {
                        await CheckSeparationAsync(player, ui, engine, calls, sid, at, mode, app.Log, started);
                        return;
                    }
                    await engine.SetAsync("sid", "no");
                    await Wait(() => !player.State.Tracks.Any(t => t.Type == "sub" && t.Selected), "subtitle off");
                    Fire(Control<Button>("实时字幕"));
                    var language = Control<ComboBox>("识别语言");
                    var code = player.State.Tracks.Single(t => t.Type == "audio" && t.Selected).Language;
                    if (code == "ita") language.SelectedIndex = language.Items.IndexOf("意大利语");
                    var start = Control<Button>("开启实时字幕");
                    if (!start.IsEnabled)
                        throw new TestFailure("Audio recognition unavailable. " + Control<TextBlock>("实时字幕状态").Text);
                    Fire(start);
                    string SpeechStatus()
                    {
                        string status = Control<TextBlock>("实时字幕状态").Text;
                        if (FindButtons(ui.DrawerItems, "开启实时字幕").Any())
                            throw new TestFailure("Recognition stopped while reading the playback buffer. " + status);
                        return status;
                    }
                    await Wait(() => SpeechStatus().Contains("已识别至"), "speech prefetch");
                    if (mode == "--emby-audio")
                    {
                        if (at + 96 < player.State.Duration)
                        {
                            int next = at + 60;
                            int boundary = (next / CaptionCache.WindowSeconds + 2) * CaptionCache.WindowSeconds;
                            await engine.CommandAsync("seek", next.ToString(), "absolute+exact");
                            await Wait(() => !player.State.Seeking && Math.Abs(player.State.Position - next) < .3 &&
                                SpeechStatus().Contains(Format.Time(boundary)), "recognition after seek");
                        }
                        if (calls.Sent != 0 || !player.State.Started || !player.State.Muted)
                            throw new TestFailure("Audio recognition changed playback or submitted text.");
                        if (item.Source is { PlaybackThreads: > 1 } server)
                        {
                            var media = (MediaSession)typeof(PlayerWindow).GetField("_session",
                                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(player)!;
                            Console.WriteLine($"  Emby threads={media.PlaybackThreads} peak={media.ParallelPeak} " +
                                $"parts={media.ParallelCompleted} fallback={media.ParallelReason ?? "none"}.");
                            if (media.PlaybackThreads != server.PlaybackThreads || media.ParallelPeak > server.PlaybackThreads ||
                                !media.ParallelFallback && media.ParallelCompleted == 0)
                                throw new TestFailure("The source thread preference was not applied to playback.");
                        }
                        await DiagnosticLogChecks.RunAsync(app.Log, root.FullName, requireAudioSeek: true);
                        Console.WriteLine("PASS  Real Emby audio from playback bytes before and after seek.");
                        return;
                    }
                    if (calls.Sent != 0) throw new TestFailure("Speech sent without opt-in.");
                    Control<CheckBox>("实时字幕翻译").IsChecked = true;
                    TextBlock? Line(string name) => Descendants<TextBlock>(ui.LayerRoot)
                        .FirstOrDefault(t => AutomationProperties.GetName(t) == name && t.IsVisible && t.Text.Length > 0);
                    await Wait(() => Control<TextBlock>("实时字幕翻译状态").Text.Contains("已翻译"), "real speech translation");
                    if (Line("实时字幕译文") == null)
                    {
                        await engine.SetAsync("pause", "no");
                        await Wait(() => Line("实时字幕译文") != null, "visible translated dialogue");
                        await engine.SetAsync("pause", "yes");
                    }
                    await Task.Delay(250);
                    var target = Line("实时字幕译文") ?? throw new TestFailure("Missing target text.");
                    var original = Line("实时字幕文本") ?? throw new TestFailure("Missing source text.");
                    var location = target.TranslatePoint(new Point(), ui);
                    if (location.Y + target.ActualHeight > original.TranslatePoint(new Point(), ui).Y + 1 ||
                        target.FontSize <= original.FontSize || !target.Text.Any(c => c is >= '\u4e00' and <= '\u9fff'))
                        throw new TestFailure("Speech layout or target language.");
                    Fire(ui.CloseDrawer);
                    await Task.Delay(500);
                    if ((location - target.TranslatePoint(new Point(), ui)).Length > 1)
                        throw new TestFailure("Speech moved with drawer.");
                    var firstSize = target.FontSize;
                    player.Width = 800;
                    await Wait(() => target.FontSize < firstSize * .85, "picture-relative speech scale");
                    Console.WriteLine($"PASS  Real speech, translation, fixed placement, scaled text {firstSize:F1} -> {target.FontSize:F1} DIP.");
                    if (mode == "--speech-ahead")
                    {
                        await Wait(() => player.State.Paused && player.State.Cache.Seconds >= 44, "paused video cache");
                        double until = player.State.Cache.BufferedUntil(player.State.Position, player.State.Duration)!.Value;
                        async Task FollowAsync(double boundary)
                        {
                            double recognizedUntil = 0;
                            var timer = Stopwatch.StartNew();
                            int recognized = 0, translated = 0, report = 0;
                            var outstanding = new Dictionary<int, int>();
                            while (translated < 4 || recognized < 4 || recognizedUntil < boundary - .2 || outstanding.Count > 0)
                            {
                                if (timer.Elapsed.TotalSeconds > 60 || calls.Sent > limit)
                                    throw new TestFailure("Speech and dialogue translation did not reach the paused playback boundary.");
                                await Task.Delay(250);
                                if (timer.Elapsed.TotalSeconds >= report)
                                {
                                    report += 5;
                                    var buffer = player.State.Cache;
                                    Console.WriteLine($"  Playback {player.State.Position:F1}s, cache {buffer.Seconds:F1}s / {buffer.Bytes / 1048576} MiB, horizons {recognized} / {translated}.");
                                }
                                await app.Log.FlushAsync();
                                int current = (int)(player.State.Position / CaptionCache.WindowSeconds);
                                outstanding.Clear();
                                foreach (string file in Directory.EnumerateFiles(app.Log.DirectoryPath, "events-*.jsonl"))
                                {
                                    using var input = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                                    using var reader = new StreamReader(input);
                                    while (reader.ReadLine() is { } line)
                                    {
                                        using var row = System.Text.Json.JsonDocument.Parse(line);
                                        var data = row.RootElement;
                                        if (!data.TryGetProperty("position", out var position)) continue;
                                        int horizon = 1 + (int)(position.GetDouble() / CaptionCache.WindowSeconds) - current;
                                        switch (data.GetProperty("event").GetString())
                                        {
                                            case "SpeechRecognized":
                                                int count = data.GetProperty("count").GetInt32();
                                                if (count > 0) outstanding[horizon] = count;
                                                recognized = Math.Max(recognized, horizon);
                                                recognizedUntil = Math.Max(recognizedUntil, position.GetDouble() + data.GetProperty("duration").GetDouble());
                                                break;
                                            case "SpeechTranslated":
                                                if (outstanding.GetValueOrDefault(horizon) == data.GetProperty("count").GetInt32())
                                                    outstanding.Remove(horizon);
                                                translated = Math.Max(translated, horizon);
                                                break;
                                        }
                                    }
                                }
                            }
                            if (!player.State.Paused || recognizedUntil > boundary + .2)
                                throw new TestFailure("Recognition exceeded the available playback range.");
                            Console.WriteLine($"PASS  Audio processed through {recognizedUntil:F2}s, video buffered to {boundary:F2}s.");
                            Console.WriteLine($"PASS  All recognized dialogue translated across {recognized} windows, {calls.Sent} calls.");
                        }
                        await FollowAsync(until);
                        await engine.SetAsync("pause", "no");
                        await Wait(() => player.State.Position >= at + 5, "resume after paused prefetch");
                        await engine.SetAsync("pause", "yes");
                        double more = await StableBuffer();
                        if (more <= until + 1) throw new TestFailure("Resume did not advance the playback buffer.");
                        await FollowAsync(more);
                        Console.WriteLine($"PASS  Resumed audio followed the new buffer to {more:F2}s.");
                    }
                    await DiagnosticLogChecks.RunAsync(app.Log, root.FullName);
                    return;
                }
                double firstBoundary = await StableBuffer();
                var videoSession = (MediaSession)typeof(PlayerWindow).GetField("_session",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(player)!;
                var network = videoSession.Received;
                double lastCue = 0;
                if (mode == "--wide-buffer")
                {
                    var current = await engine.ReadDecodedSubtitlesAsync(player.State.LoadId, sid, CancellationToken.None);
                    lastCue = current.Where(c => c.StartMs < firstBoundary * 1000).Max(c => c.EndMs) / 1000d;
                    Console.WriteLine($"  Shared={videoSession.HasPlaybackBuffer}, original={current.Length}, network={network / 1048576d:F2} MiB.");
                }
                var activeCue = mode == "--advance"
                    ? (await engine.ReadDecodedSubtitlesAsync(player.State.LoadId, sid, CancellationToken.None))
                        .First(c => c.StartMs <= at * 1000 && c.EndMs > at * 1000) : null;
                var elapsed = Stopwatch.StartNew();
                Enable(true);
                string last = "";
                double first = -1;
                await Wait(() =>
                {
                    string status = Status();
                    if (last != status)
                    {
                        last = status;
                        if (status.StartsWith("正在") || status.StartsWith("简体中文"))
                            Console.WriteLine($"  {elapsed.Elapsed.TotalSeconds:F2}s  {status}");
                        else if (status.Contains("没有对白")) throw new TestFailure("No dialogue in chosen section.");
                        else if (status.Length > 0 && !status.Contains("已翻译"))
                            throw new TestFailure("Translation stopped at " + elapsed.Elapsed.TotalSeconds.ToString("F1") + "s.");
                    }
                    if (Active() && first < 0) first = elapsed.Elapsed.TotalSeconds;
                    return Active() && status.Contains("已翻译");
                }, "first translated section");
                double total = elapsed.Elapsed.TotalSeconds;
                if (first < 0 || !player.State.Paused || Math.Abs(player.State.Position - at) > .2 ||
                    await engine.GetAsync("sub-visibility") != "no" || await engine.GetAsync("sid") != sid.ToString())
                    throw new TestFailure("Source visibility, position or paused state changed.");
                Console.WriteLine($"  First publication {first:F2}s, section complete {total:F2}s, requests {calls.Sent}, peak {calls.Peak}.");
                if (calls.Sent < 1 || calls.Peak > 3 || sidecar && (calls.Peak < 2 || first >= total))
                    throw new TestFailure("Unexpected request count or missing progressive publication.");
                var text = await engine.GetAsync("secondary-sub-text");
                if (text?.Any(c => c is >= '\u4e00' and <= '\u9fff') != true)
                    throw new TestFailure("No Chinese text at the selected playhead.");
                await MeasurePairAsync(engine, sidecar);
                if (mode == "--wide-buffer")
                {
                    Console.WriteLine($"  After enabling: {player.State.Cache.Bytes / 1048576d:F2} MiB, {player.State.Cache.Seconds:F2}s, " +
                        $"network delta={(videoSession.Received - network) / 1048576d:F2} MiB.");
                    if (lastCue < at + 180 || player.State.Cache.Bytes < 250L * 1048576)
                        throw new TestFailure("Expected more than two translation windows.");
                    string? firstTrack = await engine.GetAsync("secondary-sid");
                    var progress = typeof(PlayerWindow).GetField("_translationProgress", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    var clock = Stopwatch.StartNew();
                    double through = 0;
                    while (through < lastCue - .2 || (double)progress.GetValue(player)! < 100)
                    {
                        await Task.Delay(300);
                        await app.Log.FlushAsync();
                        foreach (string path in Directory.EnumerateFiles(app.Log.DirectoryPath, "events-*.jsonl"))
                        {
                            using var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                            using var log = new StreamReader(input);
                            while (log.ReadLine() is { } line)
                            {
                                using var record = System.Text.Json.JsonDocument.Parse(line);
                                var entry = record.RootElement;
                                if (entry.GetProperty("event").GetString() == "TranslationWindowReady")
                                    through = Math.Max(through, entry.GetProperty("position").GetDouble() + entry.GetProperty("duration").GetDouble());
                            }
                        }
                        if (clock.Elapsed.TotalSeconds > 80 || !Active() || firstTrack != await engine.GetAsync("secondary-sid"))
                            throw new TestFailure($"Translation stalled or swapped tracks during paused prefetch at {through:F2}s.");
                    }
                    if (videoSession.Received - network > 1048576 || calls.Sent == 0)
                        throw new TestFailure("Unexpected additional upstream traffic while translating a paused buffer.");
                    Console.WriteLine($"PASS  Paused translation reached {through:F2}s, last cue {lastCue:F2}s with a stable track. {calls.Sent} requests.");
                    Enable(false);
                    await Wait(() => !Active(), "deactivation after large buffer");
                    await DiagnosticLogChecks.RunAsync(app.Log, root.FullName);
                    return;
                }
                if (sidecar)
                {
                    player.Width = 820;
                    player.Height = 760;
                    await Task.Delay(500);
                    await MeasurePairAsync(engine, true);
                }
                Enable(false);
                await Wait(() => !Active(), "source restore");
                if (await engine.GetAsync("sid") != sid.ToString()) throw new TestFailure("Original subtitle not restored.");
                int sent = calls.Sent;
                Enable(true);
                await Wait(() => Active() && Status().Contains("已使用本地译文"), "section cache");
                if (calls.Sent != sent) throw new TestFailure("Translation cache unexpectedly called API.");
                if (mode == "--steady") await CheckSteadyTranslationAsync(ui, engine, sid);
                if (mode is "--emby" or "--advance" && at + 80 < player.State.Duration)
                {
                    int next = at + 41;
                    await engine.CommandAsync("seek", next.ToString(), "absolute+exact");
                    await Wait(() => !player.State.Seeking && Math.Abs(player.State.Position - next) < .3 &&
                        Active() && Status().Contains("已翻译"), "following decoded subtitle seek");
                    if (calls.Sent <= sent || await engine.GetAsync("secondary-sub-text") is not { Length: > 0 } nextText ||
                        !nextText.Any(c => c is >= '\u4e00' and <= '\u9fff'))
                        throw new TestFailure("Missing translated dialogue after seek.");
                    int afterSeek = calls.Sent;
                    await engine.CommandAsync("seek", at.ToString(), "absolute+exact");
                    await Wait(() => !player.State.Seeking && Math.Abs(player.State.Position - at) < .3 &&
                        Active() && Status().Contains("已使用本地译文"), "cached dialogue after return seek");
                    if (calls.Sent != afterSeek || await engine.GetAsync("secondary-sub-text") != text)
                        throw new TestFailure("Previous translation changed or was re-requested on seek.");
                    Console.WriteLine($"PASS  Decoded subtitle seek and return. {calls.Sent} requests total.");
                }
                Enable(false);
                await Wait(() => !Active(), "deactivation");
                if (activeCue != null) await CheckRepeatedCueAsync(engine, sid, text, activeCue);
                if (mode == "--steady") await engine.SetAsync("pause", "yes");
                await DiagnosticLogChecks.RunAsync(app.Log, root.FullName, firstRange: sidecar ? null : (at, firstBoundary, sid));
                Console.WriteLine("PASS  Network playback, genuine translation, original restoration, scoped cache.");
            }
            catch
            {
                await DiagnosticLogChecks.PrintStagesAsync(app.Log);
                throw;
            }
            finally
            {
                if (!closed.Task.IsCompleted) player.Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
        }
        finally { root.Delete(recursive: true); }
    }

    // Inspect the physical GPU lens during the actual open animation. Only the contents
    // may translate. Slot 0 is relative to the picture, not to the letterboxed window.
    private static async Task CheckDrawerGlassAsync(PlayerWindow player, PlayerOverlay ui, MpvPlayer engine)
    {
        ui.UpdateLayout();
        var timer = Stopwatch.StartNew();
        var dpi = VisualTreeHelper.GetDpi(ui);
        var viewport = engine.Snapshot.Viewport;
        int Corner(Point p)
        {
            Point q = ui.Drawer.TranslatePoint(p, ui.LayerRoot);
            int x = (int)Math.Round(q.X * dpi.DpiScaleX) - viewport.Left;
            int y = (int)Math.Round(q.Y * dpi.DpiScaleY) - viewport.Top;
            return (x & 0xffff) | (y << 16);
        }
        (int, int) Bounds() => (Corner(default), Corner(new(ui.Drawer.ActualWidth, ui.Drawer.ActualHeight)));
        var bounds = Bounds();
        bool glass = LiquidGlass.CanIlluminate(ui) && !player.VideoGlassCooling &&
            engine.Snapshot.Diagnostics.Renderer.StartsWith("gpu-next", StringComparison.Ordinal);
        int moving = 0, settled = 0;
        do
        {
            if (!ui.Drawer.IsVisible || Bounds() != bounds)
                throw new TestFailure("Drawer glass moved with its content during opening.");
            bool sliding = Math.Abs(ui.DrawerItems.RenderTransform.Value.OffsetX) > .01 || ui.Drawer.Opacity < .999;
            if (glass)
            {
                string[] options = (await engine.GetAsync("glsl-shader-opts") ?? "").Split(',', StringSplitOptions.TrimEntries);
                int Slot(string key)
                {
                    string? entry = options.FirstOrDefault(s => s.StartsWith(key, StringComparison.Ordinal));
                    return entry != null && int.TryParse(entry.AsSpan(key.Length), CultureInfo.InvariantCulture, out int value)
                        ? value : 0;
                }
                var actual = (Slot("lv_a0="), Slot("lv_b0="));
                // Visibility and layout first queue the lens on the mpv worker.
                if (actual != (0, 0))
                {
                    if (actual != bounds) throw new TestFailure("VideoGlass sampled outside the drawer bounds.");
                    if (Slot("lv_r0=") != ui.Drawer.Radius)
                        throw new TestFailure("Drawer shader radius differs from the visible glass.");
                    if (sliding) moving++;
                    else if (timer.ElapsedMilliseconds >= 220) settled++;
                }
            }
            await Task.Delay(16);
        } while (timer.ElapsedMilliseconds < 300 || glass && settled == 0 && timer.ElapsedMilliseconds < 1200);
        if (glass && settled == 0) throw new TestFailure("No settled drawer lens in the active GPU shader.");
        Console.WriteLine($"  Fixed drawer bounds, GPU sampling enabled={glass}, moving samples={moving}, settled={settled}.");
    }

    private static async Task CheckSteadyTranslationAsync(PlayerOverlay ui, MpvPlayer engine, int sid)
    {
        // Keep the drawer open until after deactivation. A pause can legitimately clear it.
        ui.UpdateLayout();
        T Named<T>(string name) where T : FrameworkElement => Descendants<T>(ui.DrawerItems)
            .Single(t => AutomationProperties.GetName(t) == name);
        var toggle = Named<CheckBox>("在线字幕翻译");
        var status = Named<TextBlock>("翻译状态");
        var slider = Named<Slider>("双语字幕位置");
        var ai = Descendants<Button>(ui.DrawerItems).Single(b =>
            AutomationProperties.GetName(b).EndsWith("（AI 翻译）", StringComparison.Ordinal));
        var children = ui.DrawerItems.Children.Cast<UIElement>().ToArray();
        Rect Bounds(FrameworkElement element) => new(element.TranslatePoint(default, ui.LayerRoot), element.RenderSize);
        var initial = (Bounds(status), Bounds(slider), Bounds(ai), slider.Value);
        var messages = new List<string> { status.Text };
        var property = DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock))!;
        void Changed(object? sender, EventArgs e) => messages.Add(status.Text);

        // Track snapshots are published immediately on the native worker. A sampler alone
        // could miss a switch to the original track between two WPF dispatcher turns.
        var snapshots = new ConcurrentQueue<PlaybackSnapshot>();
        var before = engine.Snapshot;
        int prior = before.Tracks.Single(t => t.Translated && t.Selected).Id;
        int swaps = 0, samples = 0;
        var bilingual = new HashSet<string>(StringComparer.Ordinal);
        static bool Han(string line) => line.Any(c => c is >= '\u4e00' and <= '\u9fff');
        void CheckTracks()
        {
            while (snapshots.TryDequeue(out var state))
            {
                var main = state.Tracks.SingleOrDefault(t => t.Type == "sub" && t.Selected && t.Secondary);
                if (state.LoadId != before.LoadId || main is not { Translated: true } ||
                    !state.Tracks.Any(t => t.Type == "sub" && !t.Secondary && t.Selected && t.Id == sid && !t.Translated))
                    throw new TestFailure($"Lost the AI or source track after {state.Position - before.Position:F2}s.");
                if (prior != main.Id) swaps++;
                prior = main.Id;
            }
        }
        property.AddValueChanged(status, Changed);
        engine.Changed += snapshots.Enqueue;
        try
        {
            var timer = Stopwatch.StartNew();
            await engine.SetAsync("pause", "no");
            while (engine.Snapshot.Position - before.Position < 15)
            {
                if (timer.Elapsed.TotalSeconds > 35 || ui.ErrorButtons.IsVisible)
                    throw new TestFailure("Continuous translation playback stalled.");
                CheckTracks();
                if (!ui.Drawer.IsVisible || !children.SequenceEqual(ui.DrawerItems.Children.Cast<UIElement>()) ||
                    !status.IsDescendantOf(ui.DrawerItems) || !slider.IsDescendantOf(ui.DrawerItems) ||
                    !toggle.IsDescendantOf(ui.DrawerItems) || !ai.IsDescendantOf(ui.DrawerItems))
                    throw new TestFailure("The subtitle drawer controls were rebuilt during playback.");
                if (toggle.IsChecked != true || !Descendants<TextBlock>(ai).Any(t => t.Text == Glyph.Check) ||
                    initial != (Bounds(status), Bounds(slider), Bounds(ai), slider.Value))
                    throw new TestFailure("AI selection, status height or subtitle controls moved during playback.");
                if (messages.Count > 2 || messages.Count == 2 && !messages[1].Contains("已翻译"))
                    throw new TestFailure("Translation status reverted during background work.");
                if (await engine.GetAsync("sub-visibility") != "no")
                    throw new TestFailure("Original source became visible over the combined subtitle track.");
                var lines = (await engine.GetAsync("secondary-sub-text") ?? "").ReplaceLineEndings("\n").Split('\n')
                    .Select(SubtitleCue.NormalizeText).Where(s => s.Any(char.IsLetter)).ToArray();
                var originals = lines.Where(s => !Han(s)).ToArray();
                var targets = lines.Where(Han).ToArray();
                // Different speakers can legitimately share a translation.
                if (originals.Distinct().Count() != originals.Length ||
                    originals.Length <= 1 && targets.Distinct().Count() != targets.Length)
                    throw new TestFailure($"Repeated subtitle row at {engine.Snapshot.Position:F2}s.");
                if (originals.Length > 0 && targets.Length > 0) bilingual.Add(string.Join('\n', originals));
                samples++;
                await Task.Delay(80);
            }
            CheckTracks();
            if (samples < 30 || bilingual.Count < 2)
                throw new TestFailure("Insufficient moving bilingual dialogue to validate playback.");
            Console.WriteLine($"PASS  Continuous playback {engine.Snapshot.Position - before.Position:F2}s, {samples} samples, " +
                $"{bilingual.Count} bilingual cues, {swaps} physical AI track changes, {messages.Count - 1} status changes.");
        }
        finally
        {
            engine.Changed -= snapshots.Enqueue;
            property.RemoveValueChanged(status, Changed);
        }
    }

    private static async Task MeasureCacheLimitAsync(MpvPlayer engine, int limit)
    {
        const long mib = 1024L * 1024;
        string? bytes = await engine.GetAsync("demuxer-max-bytes");
        string? seconds = await engine.GetAsync("cache-secs");
        Console.WriteLine($"  Requested {limit} MiB, demuxer-max-bytes={bytes}, cache-secs={seconds}.");
        if (bytes != (limit * mib).ToString(CultureInfo.InvariantCulture))
            throw new TestFailure("Native byte budget did not match settings.");
        var timer = Stopwatch.StartNew();
        var nextReport = TimeSpan.FromSeconds(10);
        long previous = -1;
        var changed = TimeSpan.Zero;
        while (true)
        {
            await Task.Delay(200);
            var cache = engine.Snapshot.Cache;
            if (cache.Bytes != previous) changed = timer.Elapsed;
            previous = cache.Bytes;
            bool stable = timer.Elapsed - changed > TimeSpan.FromSeconds(3);
            if (timer.Elapsed >= nextReport || stable || cache.Eof)
            {
                Console.WriteLine($"  {timer.Elapsed.TotalSeconds:F2}s, {cache.Bytes / (double)mib:F2} MiB forward, {cache.Seconds:F2}s buffered, eof={cache.Eof}.");
                nextReport += TimeSpan.FromSeconds(10);
            }
            if (stable || cache.Eof)
            {
                if (cache.Bytes > (limit + 4) * mib || !cache.Eof && cache.Bytes < limit * mib * 0.98)
                    throw new TestFailure("Buffer stopped outside the configured byte budget.");
                Console.WriteLine("PASS  Playback queue reached configured limit or end of input.");
                return;
            }
            if (timer.Elapsed.TotalMinutes > 4) throw new TestFailure("Cache measurement timeout.");
        }
    }

    private static async Task CheckRepeatedCueAsync(MpvPlayer engine, int sid, string pair, SubtitleCue cue)
    {
        // Reuse dialogue from the playing stream and the actual service answer.
        // Replay the same packet with a different wrap and a pending translation.
        var state = engine.Snapshot;
        string target = SubtitleCue.NormalizeText(pair.Split('\n')[0]);
        var duplicate = cue with { Text = "\u200b" + cue.Text.Replace(' ', '\n') };
        Task Publish(string line) => engine.ApplyTranslationAsync(state.LoadId, sid, [cue, duplicate],
            [line, ""], "zh", CancellationToken.None, partial: true);
        try
        {
            await Publish(target);
            await Task.Delay(240);
            string rendered = SubtitleCue.NormalizeText(await engine.GetAsync("secondary-sub-text") ?? "");
            string id = await engine.GetAsync("secondary-sid") ?? throw new TestFailure("Missing translated sid.");
            if (rendered != SubtitleCue.NormalizeText(target + " " + cue.Text))
                throw new TestFailure("A repeated current cue was not rendered as a single pair.");
            await Publish(target);
            if (id != await engine.GetAsync("secondary-sid")) throw new TestFailure("Identical content reinstalled.");
            await Publish(cue.Text);
            await Task.Delay(240);
            if (SubtitleCue.NormalizeText(await engine.GetAsync("secondary-sub-text") ?? "") != SubtitleCue.NormalizeText(cue.Text))
                throw new TestFailure("An unchanged translation repeated the source.");
            Console.WriteLine("PASS  Overlapping original, identical translation and unchanged subtitle id.");
        }
        finally { await engine.ClearTranslationAsync(state.LoadId); }
    }

    private static async Task MeasurePairAsync(MpvPlayer engine, bool single)
    {
        await Task.Delay(300);
        var pair = await engine.CaptureWindowAsync();
        await engine.SetAsync("secondary-sub-visibility", "no");
        await Task.Delay(300);
        var clean = await engine.CaptureWindowAsync();
        await engine.SetAsync("secondary-sub-visibility", "yes");
        if (pair.Width != clean.Width || pair.Height != clean.Height) throw new TestFailure("Window resized during comparison.");
        // Only count changed pixels. Burned-in subtitles are present in both frames.
        var white = new List<int>();
        var yellow = new List<int>();
        for (int i = 0; i < pair.Bgr32.Length; i += 4)
        {
            int b = pair.Bgr32[i], g = pair.Bgr32[i + 1], r = pair.Bgr32[i + 2];
            if (Math.Abs(b - clean.Bgr32[i]) + Math.Abs(g - clean.Bgr32[i + 1]) + Math.Abs(r - clean.Bgr32[i + 2]) < 80) continue;
            int row = i / 4 / pair.Width;
            if (r > 210 && g > 210 && b > 210) white.Add(row);
            if (r > 190 && g > 170 && b < 110) yellow.Add(row);
        }
        if (white.Count < 30 || yellow.Count < 30) throw new TestFailure($"Missing painted lanes: {white.Count}, {yellow.Count}.");
        Console.WriteLine($"  {pair.Width}x{pair.Height}, target y={white.Min()}–{white.Max()}, source y={yellow.Min()}–{yellow.Max()}.");
        int height = engine.Snapshot.Viewport.PictureHeight;
        if (single && (yellow.Max() - yellow.Min() > height * .052 || yellow.Min() - white.Max() > height * .04))
            throw new TestFailure("A single-line source occupies a second row.");
        if (white.Max() >= yellow.Min()) throw new TestFailure("Bilingual order or overlap.");
    }
}
