using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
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
            !SubtitleTranslationOptions.HasOpenAiKey) throw new TestFailure("A remote input and OPENAI_API_KEY are required.");
        bool sidecar = mode == "--sidecar";
        var root = Directory.CreateTempSubdirectory("LovisPlayer-stream-");
        try
        {
            int limit = mode == "--speech-ahead" ? 9 : 7;
            var calls = new LiveCalls(limit);
            using var app = new PlayerServices(root.FullName, translationHttp: new(calls));
            app.Settings.Player = new() { Mute = true, Volume = 0, Resume = false, AutoNext = false };
            if (mode != "--speech-ahead") app.Settings.Player.BufferMb = 32;
            app.Settings.KeepHistory = app.Settings.ReportProgress = app.Settings.Danmaku.Enabled = false;
            app.Settings.SubtitleTranslation = new()
            {
                Endpoint = SubtitleTranslationOptions.OpenAiBase,
                TargetLanguage = "zh-CN",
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
            player.Show();
            try
            {
                var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
                T Control<T>(string name) where T : FrameworkElement => Descendants<T>(ui.DrawerItems)
                    .Single(t => AutomationProperties.GetName(t) == name);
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
                await Wait(() => player.State.Started && player.State.Tracks.Any(t => t.Type == "sub" && t.Id == sid), "playback");
                var engine = (MpvPlayer)typeof(PlayerWindow).GetProperty("Engine", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(player)!;
                await engine.SetAsync("pause", "yes");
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
                if (speechModel != null)
                {
                    var models = Directory.CreateDirectory(Path.Combine(root.FullName, "speech-models"));
                    File.Copy(speechModel, Path.Combine(models.FullName, "ggml-tiny.bin"));
                    await engine.SetAsync("sid", "no");
                    await Wait(() => !player.State.Tracks.Any(t => t.Type == "sub" && t.Selected), "subtitle off");
                    Fire(Control<Button>("实时字幕"));
                    var language = Control<ComboBox>("识别语言");
                    var code = player.State.Tracks.Single(t => t.Type == "audio" && t.Selected).Language;
                    if (code == "ita") language.SelectedIndex = language.Items.IndexOf("意大利语");
                    Fire(Control<Button>("开启实时字幕"));
                    if (mode == "--emby-audio")
                    {
                        await Wait(() => Control<TextBlock>("实时字幕状态").Text.Contains("已识别至") ||
                            FindButtons(ui, "改用播放声音识别").Any(), "audio recognition or recovery action");
                        if (!FindButtons(ui, "改用播放声音识别").Any() && at + 96 < player.State.Duration)
                        {
                            int next = at + 60;
                            int boundary = (next / CaptionCache.WindowSeconds + 2) * CaptionCache.WindowSeconds;
                            await engine.CommandAsync("seek", next.ToString(), "absolute+exact");
                            await Wait(() => !player.State.Seeking && Math.Abs(player.State.Position - next) < .3 &&
                                (Control<TextBlock>("实时字幕状态").Text.Contains(Format.Time(boundary)) ||
                                 FindButtons(ui, "改用播放声音识别").Any()), "recognition after seek");
                        }
                        if (FindButtons(ui, "改用播放声音识别").Any())
                            throw new TestFailure("Could not read the playing stream without loopback.");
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
                    await Wait(() => Control<TextBlock>("实时字幕状态").Text.Contains("已识别至"), "speech prefetch");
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
                void Enable(bool value) => Control<CheckBox>("在线字幕翻译").IsChecked = value;
                string Status() => Control<TextBlock>("翻译状态").Text;
                bool Active() => player.State.Tracks.Any(t => t.Translated && t.Selected);
                double firstBoundary = await StableBuffer();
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
                    await engine.GetAsync("secondary-sub-visibility") != "no" || await engine.GetAsync("secondary-sid") != sid.ToString())
                    throw new TestFailure("Source visibility, position or paused state changed.");
                Console.WriteLine($"  First publication {first:F2}s, section complete {total:F2}s, requests {calls.Sent}, peak {calls.Peak}.");
                if (calls.Sent < 1 || calls.Peak > 3 || sidecar && (calls.Peak < 2 || first >= total))
                    throw new TestFailure("Unexpected request count or missing progressive publication.");
                var text = await engine.GetAsync("sub-text");
                if (text?.Any(c => c is >= '\u4e00' and <= '\u9fff') != true)
                    throw new TestFailure("No Chinese text at the selected playhead.");
                await MeasurePairAsync(engine, sidecar);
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
                if (mode is "--emby" or "--advance" && at + 80 < player.State.Duration)
                {
                    int next = at + 41;
                    await engine.CommandAsync("seek", next.ToString(), "absolute+exact");
                    await Wait(() => !player.State.Seeking && Math.Abs(player.State.Position - next) < .3 &&
                        Active() && Status().Contains("已翻译"), "following decoded subtitle seek");
                    if (calls.Sent <= sent || await engine.GetAsync("sub-text") is not { Length: > 0 } nextText ||
                        !nextText.Any(c => c is >= '\u4e00' and <= '\u9fff'))
                        throw new TestFailure("Missing translated dialogue after seek.");
                    int afterSeek = calls.Sent;
                    await engine.CommandAsync("seek", at.ToString(), "absolute+exact");
                    await Wait(() => !player.State.Seeking && Math.Abs(player.State.Position - at) < .3 &&
                        Active() && Status().Contains("已使用本地译文"), "cached dialogue after return seek");
                    if (calls.Sent != afterSeek || await engine.GetAsync("sub-text") != text)
                        throw new TestFailure("Previous translation changed or was re-requested on seek.");
                    Console.WriteLine($"PASS  Decoded subtitle seek and return. {calls.Sent} requests total.");
                }
                Enable(false);
                await Wait(() => !Active(), "deactivation");
                await DiagnosticLogChecks.RunAsync(app.Log, root.FullName, firstBoundary: sidecar ? null : firstBoundary);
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

    private static async Task MeasurePairAsync(MpvPlayer engine, bool single)
    {
        await Task.Delay(300);
        var pair = await engine.CaptureWindowAsync();
        await engine.SetAsync("sub-visibility", "no");
        await Task.Delay(300);
        var clean = await engine.CaptureWindowAsync();
        await engine.SetAsync("sub-visibility", "yes");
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
