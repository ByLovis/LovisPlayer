using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Desktop.Services;
using LovisPlayer.Playback;

namespace LovisPlayer.UiTests;

internal static partial class Program
{
    // A silent recognition window still advances the clock. Every non-empty
    // window must have its own completed translation with the exact line count.
    private static async Task<(double Text, double Recognized, Dictionary<int, int> Speech,
        Dictionary<int, int> Translated, int Pending)> ReadCoverageAsync(DiagnosticLog log, double start)
    {
        double text = 0, recognized = start;
        var speech = new Dictionary<int, int>();
        var translated = new Dictionary<int, int>();
        foreach (var row in await DiagnosticLogChecks.ReadLiveAsync(log))
        {
            string? kind = row.GetProperty("event").GetString();
            if (kind is "SpeechTranslationError" or "SpeechError" or "TranslationError")
            {
                int code = row.TryGetProperty("status", out var status) ? status.GetInt32() : 0;
                string? reason = row.TryGetProperty("error", out var type) ? type.GetString() : "unknown";
                throw new TestFailure($"A live model failed during the full-window check ({kind}, {reason}, HTTP {code}).");
            }
            if (kind is "SubtitleExtractEmby" or "SubtitleExtractWindow" or "SubtitleExtractFile")
                throw new TestFailure("Unexpected independent extraction during shared-buffer translation.");
            if (!row.TryGetProperty("position", out var pos)) continue;
            double at = pos.GetDouble();
            int index = (int)(at / CaptionCache.WindowSeconds);
            switch (kind)
            {
                case "TranslationWindowReady":
                    text = Math.Max(text, at + row.GetProperty("duration").GetDouble());
                    break;
                case "SpeechRecognized":
                    if (at > recognized + .2) throw new TestFailure($"Hole in speech coverage at {recognized:F3}s.");
                    recognized = Math.Max(recognized, at + row.GetProperty("duration").GetDouble());
                    speech[index] = row.GetProperty("count").GetInt32();
                    break;
                case "SpeechTranslated":
                    translated[index] = row.GetProperty("count").GetInt32();
                    break;
            }
        }
        int pending = speech.Count(pair => translated.GetValueOrDefault(pair.Key) != pair.Value);
        return (text, recognized, speech, translated, pending);
    }

    // A translated last line alone cannot prove that intermediate lines were
    // translated. Inspect the isolated run's actual protected cache, matching
    // the same packet on either side of a 40s bucket edge. Never print text.
    private static async Task<int> CountCoveredCuesAsync(SubtitleCache cache, byte[] key, SubtitleCue[] expected)
    {
        const int bucketMs = 40_000;
        var saved = new List<SubtitleCue>();
        foreach (int bucket in expected.SelectMany(c => new[] { Math.Max(0, c.StartMs - 150) / bucketMs,
            (c.StartMs + 150) / bucketMs }).Distinct())
        {
            var id = SHA256.HashData([.. key, .. "decoded-v1"u8, .. BitConverter.GetBytes(bucket)]);
            var result = await cache.ReadAsync(id, CancellationToken.None).ConfigureAwait(false);
            if (result != null) saved.AddRange(result.Source); // ReadAsync validates all corresponding translations.
        }
        var byText = saved.ToLookup(c => SubtitleCue.NormalizeText(c.Text));
        return expected.Count(c => byText[SubtitleCue.NormalizeText(c.Text)].Any(s =>
            Math.Abs(c.StartMs - s.StartMs) <= 150 &&
            Math.Min(c.EndMs, s.EndMs) - Math.Max(c.StartMs, s.StartMs) >=
                Math.Min(c.EndMs - c.StartMs, s.EndMs - s.StartMs) / 2d));
    }

    private static async Task CheckLargeCoverageAsync(PlayerWindow player, PlayerOverlay ui, MpvPlayer engine,
        LiveCalls calls, int sid, DiagnosticLog log, Action sample)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var app = (PlayerServices)typeof(PlayerWindow).GetField("_app", flags)!.GetValue(player)!;
        var media = (MediaSession)typeof(PlayerWindow).GetField("_session", flags)!.GetValue(player)!;
        var audio = player.State.Tracks.Single(t => t.Type == "audio" && t.Selected && !t.External);
        var track = player.State.Tracks.Single(t => t.Type == "sub" && t.Id == sid && t.Selected && !t.External);
        var pcm = media.AudioBuffer ?? throw new TestFailure("Missing separated audio store.");
        var subs = media.BufferedSubtitles;
        long Network() => media.Received ?? throw new TestFailure("Missing relay transfer counter.");
        double End() => player.State.Cache.BufferedUntil(player.State.Position, player.State.Duration) ?? 0;
        T Control<T>(string name) where T : FrameworkElement => Descendants<T>(ui.DrawerItems)
            .Single(t => AutomationProperties.GetName(t) == name);
        long load = player.State.LoadId, bytes = Network(), reused = pcm.Hits;
        double start = player.State.Position, end = End();
        if (!player.State.Paused || end <= start || !log.Enabled || calls.Sent != 0)
            throw new TestFailure("Expected isolated paused playback without any prior translation requests.");
        string target = app.Settings.SubtitleTranslation.Target(SubtitleTranslationDialog.UiLanguage(player));
        var key = await SubtitleCache.KeyAsync(media, track, player.State.TimelineEdition, target, null, CancellationToken.None);
        SubtitleCue[] ReadCues() => subs.Read(load, track, (int)(start * 1000), (int)(end * 1000), player.State.TimelineEdition);
        var cues = ReadCues();
        int revision = subs.Revision;
        Console.WriteLine($"  AI start {start:F3}–{end:F3}s. Audio through {pcm.ThroughSeconds:F3}s, " +
            $"text through {subs.ThroughSeconds:F3}s, {cues.Length} cues. Media counter {bytes}.");
        var timer = Stopwatch.StartNew();
        void Check()
        {
            sample();
            if (!player.State.Paused || player.State.LoadId != load || player.State.Seeking || ui.ErrorButtons.IsVisible ||
                Math.Abs(player.State.Position - start) > .2 || Math.Abs(End() - end) > .2 || calls.Sent > 180 ||
                timer.Elapsed.TotalMinutes >= 12)
                throw new TestFailure($"Playback or budget changed at {timer.Elapsed.TotalSeconds:F2}s, " +
                    $"media delta {Network() - bytes} bytes, {calls.Sent} requests.");
        }
        Check();
        Control<CheckBox>("在线字幕翻译").IsChecked = true;
        await Task.Delay(150);
        Fire(Control<Button>("实时字幕"));
        var language = Control<ComboBox>("识别语言");
        string? selected = audio.Language.Split(['-', '_'], 2)[0].ToLowerInvariant() switch
        {
            "eng" or "en" => "英语",
            "spa" or "es" => "西班牙语",
            "ita" or "it" => "意大利语",
            "jpn" or "ja" => "日语",
            "kor" or "ko" => "韩语",
            "zho" or "chi" or "zh" => "中文",
            "deu" or "ger" or "de" => "德语",
            "fra" or "fre" or "fr" => "法语",
            _ => null
        };
        if (selected != null && language.Items.Contains(selected)) language.SelectedItem = selected;
        Fire(Control<Button>("开启实时字幕"));
        Control<CheckBox>("实时字幕翻译").IsChecked = true;
        int nextReport = 0;
        double? first = null;
        while (true)
        {
            for (int i = 0; i < 8; i++)
            {
                await Task.Delay(150);
                Check();
                if (first == null && player.State.Tracks.Any(t => t.Translated && t.Selected))
                {
                    first = timer.Elapsed.TotalSeconds;
                    Console.WriteLine($"  First active translated track after {first:F2}s.");
                }
            }
            if (revision != subs.Revision)
            {
                cues = ReadCues();
                revision = subs.Revision;
            }
            var (text, recognized, speech, translated, pending) = await Task.Run(() => ReadCoverageAsync(log, start));
            double last = cues.Length == 0 ? 0 : cues.Max(c => c.EndMs) / 1000d;
            bool complete = first != null && cues.Length > 0 && text >= last - .2 && recognized >= end - .2 &&
                pending == 0 && translated.Count > 0 && subs.ThroughSeconds >= end - .35;
            if (timer.Elapsed.TotalSeconds >= nextReport || complete)
            {
                nextReport += 10;
                Console.WriteLine($"  AI {timer.Elapsed.TotalSeconds:F2}s, embedded {text:F3}/{last:F3}s ({cues.Length} cues), " +
                    $"speech {recognized:F3}/{end:F3}s ({speech.Count} windows, {speech.Values.Count(c => c == 0)} silent), " +
                    $"translation {translated.Values.Sum()}/{speech.Values.Sum()} lines, {pending} pending windows, " +
                    $"prepared audio/text {pcm.ThroughSeconds:F3}/{subs.ThroughSeconds:F3}s, " +
                    $"{calls.Sent} requests, media delta {Network() - bytes} bytes.");
            }
            if (!complete) continue;
            int matched = await CountCoveredCuesAsync(app.SubtitleCache, key, cues);
            Check();
            Console.WriteLine($"  Verified saved subtitle translations {matched}/{cues.Length}, " +
                $"audio hits {pcm.Hits - reused}, media delta {Network() - bytes} bytes, {calls.Sent} requests.");
            if (matched != cues.Length || recognized > end + .2 || calls.Sent == 0 || pcm.Hits <= reused ||
                pcm.ThroughSeconds < end - .35 || Network() != bytes || await engine.GetAsync("sid") != sid.ToString() ||
                !player.State.Tracks.Any(t => t.Translated && t.Selected))
                throw new TestFailure("Incomplete AI coverage, changed source, or additional media traffic.");
            Fire(ui.CloseDrawer);
            Console.WriteLine("PASS  Verified each embedded cue, continuous speech windows and translated recognition through the live buffer.");
            return;
        }
    }
}
