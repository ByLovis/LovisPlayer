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
    // Real HTTPS media and translation requests only. No media URL, dialogue or
    // model response is printed. Do not change tracks after the initial seek.
    private static async Task CheckSeparationAsync(PlayerWindow player, PlayerOverlay ui, MpvPlayer engine,
        LiveCalls calls, int sid, int start, string mode, DiagnosticLog log, Stopwatch timer)
    {
        const long mib = 1024L * 1024;
        var media = (MediaSession)typeof(PlayerWindow).GetField("_session",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(player)!;
        var raw = media.Buffer ?? throw new TestFailure("The network stream did not use the shared buffer.");
        var audio = player.State.Tracks.Single(t => t.Type == "audio" && t.Selected && !t.External);
        bool full = mode == "--separation-full";
        bool toEnd = mode == "--separation-end";
        using var process = Process.GetCurrentProcess();
        long peakRaw = 0;
        long Network() => media.Received ?? throw new TestFailure("Missing media transfer counter.");
        double End() => player.State.Cache.BufferedUntil(player.State.Position, player.State.Duration) ?? 0;
        T Control<T>(string name) where T : FrameworkElement => Descendants<T>(ui.DrawerItems)
            .Single(t => AutomationProperties.GetName(t) == name);
        bool Active() => player.State.Tracks.Any(t => t.Translated && t.Selected);
        void Report()
        {
            process.Refresh();
            Console.WriteLine($"  {timer.Elapsed.TotalSeconds:F2}s at {player.State.Position:F2}/{player.State.Duration:F2}s. " +
                $"Video to {End():F2}s ({player.State.Cache.Bytes / (double)mib:F2} MiB), " +
                $"audio to {media.AudioBuffer?.ThroughSeconds:F2}s ({media.AudioBuffer?.StoredBytes / (double)mib:F2} MiB), " +
                $"subtitles to {media.BufferedSubtitles.ThroughSeconds:F2}s ({media.BufferedSubtitles.CueCount} cues), " +
                $"peak raw {peakRaw / (double)mib:F2} MiB, cumulative spill {raw.SpilledBytes / (double)mib:F2} MiB, " +
                $"process private {process.PrivateMemorySize64 / (double)mib:F2} MiB, managed {GC.GetTotalMemory(false) / (double)mib:F2} MiB.");
        }
        async Task Wait(Func<bool> ready, string stage, int seconds = 60)
        {
            var watch = Stopwatch.StartNew();
            int nextReport = 10;
            while (!ready())
            {
                peakRaw = Math.Max(peakRaw, raw.StoredBytes);
                if (watch.Elapsed.TotalSeconds >= nextReport)
                {
                    nextReport += 10;
                    Report();
                }
                if (ui.ErrorButtons.IsVisible || watch.Elapsed.TotalSeconds > seconds || timer.Elapsed.TotalSeconds > 300 || peakRaw > 136 * mib ||
                    player.State.Cache.Bytes > (toEnd ? 1800 : 760) * mib)
                    throw new TestFailure($"Separation failed or test budget exceeded at {stage}.");
                await Task.Delay(40);
            }
        }

        // Wait for the final partial segment and for media traffic to stop. A seek can
        // legitimately increase read-ahead. Measure its bytes separately from the AI.
        async Task Stable(int position, double span)
        {
            long last = Network();
            var idle = Stopwatch.StartNew();
            await Wait(() =>
            {
                long current = Network();
                if (current != last) idle.Restart();
                last = current;
                double end = End();
                return player.State.Paused && !player.State.Seeking && Math.Abs(player.State.Position - position) < .25 &&
                    end >= position + span && idle.Elapsed.TotalSeconds > 2 &&
                    media.AudioBuffer?.ThroughSeconds >= end - .35 && media.BufferedSubtitles.ThroughSeconds >= end - .35;
            }, "paused separation", 210);
            Report();
        }

        async Task CheckThroughAsync(double boundary, double lastCue, long bytes)
        {
            // Check each recognized window including the partial tail. Silence
            // advances the speech clock but must not require an API request.
            var interval = Stopwatch.StartNew();
            int next = 0;
            while (true)
            {
                await Task.Delay(500);
                double text = 0, recognized = start;
                var speech = new Dictionary<int, int>();
                var translated = new Dictionary<int, int>();
                foreach (var row in await DiagnosticLogChecks.ReadLiveAsync(log))
                {
                    string? kind = row.GetProperty("event").GetString();
                    if (kind is "SpeechTranslationError" or "SpeechError" or "TranslationError")
                        throw new TestFailure("A live model failed during the full-window check.");
                    if (!row.TryGetProperty("position", out var pos)) continue;
                    double at = pos.GetDouble();
                    int index = (int)(at / CaptionCache.WindowSeconds);
                    switch (kind)
                    {
                        case "TranslationWindowReady":
                            text = Math.Max(text, at + row.GetProperty("duration").GetDouble());
                            break;
                        case "SpeechRecognized":
                            if (at > recognized + .2) throw new TestFailure("Hole in speech coverage.");
                            recognized = Math.Max(recognized, at + row.GetProperty("duration").GetDouble());
                            speech[index] = row.GetProperty("count").GetInt32();
                            break;
                        case "SpeechTranslated":
                            translated[index] = row.GetProperty("count").GetInt32();
                            break;
                    }
                }
                int pending = speech.Count(pair => translated.GetValueOrDefault(pair.Key) != pair.Value);
                if (!Active() || !player.State.Paused || Network() != bytes || calls.Sent > 55 ||
                    timer.Elapsed.TotalSeconds > 300 || recognized > boundary + .2 || Math.Abs(End() - boundary) > .2)
                    throw new TestFailure("Unexpected media reads, changed boundary, timeout or request budget exceeded.");
                bool done = text >= lastCue - .2 && recognized >= boundary - .2 && pending == 0 && translated.Count > 0;
                if (done || interval.Elapsed.TotalSeconds >= next)
                {
                    next += 10;
                    Console.WriteLine($"  {timer.Elapsed.TotalSeconds:F2}s: subtitle translation {text:F2}/{lastCue:F2}s, " +
                        $"recognition {recognized:F2}/{boundary:F2}s, {speech.Count} windows, {translated.Values.Sum()}/{speech.Values.Sum()} " +
                        $"speech lines translated, {pending} windows pending, {calls.Sent} requests.");
                }
                if (!done) continue;
                Report();
                Console.WriteLine("PASS  Last embedded cue and all recognized dialogue translated through the paused buffer.");
                return;
            }
        }

        async Task Consume(int position)
        {
            long bytes = Network();
            double boundary = End();
            var track = player.State.Tracks.Single(t => t.Type == "sub" && t.Id == sid);
            var cues = full ? media.BufferedSubtitles.Read(player.State.LoadId, track, start * 1000, (int)(boundary * 1000)) : [];
            long hits = media.BufferedSubtitles.Hits;
            int sent = calls.Sent;
            var clock = Stopwatch.StartNew();
            Control<CheckBox>("在线字幕翻译").IsChecked = true;
            await Wait(Active, "embedded translation");
            if (calls.Sent <= sent || media.BufferedSubtitles.Hits <= hits || await engine.GetAsync("sid") != sid.ToString())
                throw new TestFailure("The live subtitle request did not use the separated text and original track.");
            // The chosen first position contains dialogue. A later in-cache seek
            // can land between lines and need not have text on the current frame.
            if (position == start && (await engine.GetAsync("secondary-sub-text"))?.Any(c => c is >= '\u4e00' and <= '\u9fff') != true)
                throw new TestFailure("The first translated subtitle is missing.");
            double first = clock.Elapsed.TotalSeconds;
            if (!full)
            {
                Control<CheckBox>("在线字幕翻译").IsChecked = false;
                await Wait(() => !Active(), "subtitle deactivation");
            }
            long afterText = Network();
            var pcm = media.AudioBuffer ?? throw new TestFailure("Missing separated audio.");
            long reused = pcm.Hits;
            Fire(Control<Button>("实时字幕"));
            var language = Control<ComboBox>("识别语言");
            if (audio.Language == "ita") language.SelectedIndex = language.Items.IndexOf("意大利语");
            Fire(Control<Button>("开启实时字幕"));
            await Wait(() => Control<TextBlock>("实时字幕状态").Text.Contains("已识别至"), "speech recognition");
            if (pcm.Hits <= reused) throw new TestFailure("Recognition did not use previously extracted audio.");
            int speech = calls.Sent;
            Control<CheckBox>("实时字幕翻译").IsChecked = true;
            if (full)
            {
                Console.WriteLine($"  Starting simultaneous translation. {cues.Length} extracted cues, first subtitle {first:F2}s.");
                await CheckThroughAsync(boundary, cues.Max(c => c.EndMs) / 1000d, bytes);
            }
            else await Wait(() => Control<TextBlock>("实时字幕翻译状态").Text.Contains("已翻译"), "speech translation");
            Fire(Control<Button>("关闭实时字幕"));
            Fire(Control<Button>("返回字幕"));
            await Task.Delay(500);
            long final = Network();
            Console.WriteLine($"  At {position}s first subtitle {first:F2}s, elapsed {clock.Elapsed.TotalSeconds:F2}s. " +
                $"API dispatches {calls.Sent - sent}, subtitle hits {media.BufferedSubtitles.Hits - hits}, audio hits {pcm.Hits - reused}, " +
                $"new media bytes before speech {afterText - bytes}, after {final - afterText}.");
            if (!player.State.Paused || Math.Abs(player.State.Position - position) > .25 || calls.Sent <= speech || final != bytes)
                throw new TestFailure("Read-ahead required further media traffic, moved the paused playhead or did not translate speech.");
        }

        if (toEnd)
        {
            Console.WriteLine("  Native 8192 MiB, default time settings, wait for EOF without enabling recognition or translation.");
            await Stable(start, player.State.Duration - start - .5);
            if (!player.State.Cache.Eof || media.AudioBuffer?.Covers(audio, start + .5, End() - start - 1) != true ||
                media.BufferedSubtitles.CueCount == 0 || calls.Sent != 0)
                throw new TestFailure("Incomplete preparation at EOF.");
            Console.WriteLine("PASS  Audio and embedded subtitles prepared to EOF without AI requests.");
            return;
        }
        Console.WriteLine("  Native forward limit 8192 MiB. Test-only time ceiling 430s.");
        await Stable(start, 425);
        if (player.State.Cache.Bytes <= 384 * mib || media.BufferedSubtitles.CueCount < 2 || calls.Sent != 0 ||
            media.AudioBuffer?.Covers(audio, start + 2, 400) != true)
            throw new TestFailure("Expected continuous audio and text before enabling AI, beyond the old 384 MiB limit.");
        await Consume(start);
        Console.WriteLine("PASS  Delayed activation used previously separated audio and text without downloading media.");
        if (mode != "--separation-seek") return;

        long before = Network();
        int next = start + 160;
        await engine.SetAsync("cache-secs", "220");
        await engine.CommandAsync("seek", next.ToString(), "absolute+exact");
        await Stable(next, 215);
        Console.WriteLine($"  Seek-only media delta {(Network() - before) / (double)mib:F2} MiB.");
        await Consume(next);
        Console.WriteLine("PASS  Both live translation paths reused separated tracks after an in-cache seek.");
    }
}
