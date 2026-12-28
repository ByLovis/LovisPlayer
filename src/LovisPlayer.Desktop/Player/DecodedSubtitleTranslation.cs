using System.Security.Cryptography;
using LovisPlayer.Playback;

namespace LovisPlayer.Desktop;

internal sealed partial class PlayerWindow
{
    // Text demuxers can revise an inferred end time when a later packet arrives.
    private sealed class CueIdentity : IEqualityComparer<SubtitleCue>
    {
        public bool Equals(SubtitleCue? x, SubtitleCue? y) => x?.StartMs == y?.StartMs && x?.Text == y?.Text;
        public int GetHashCode(SubtitleCue cue) => HashCode.Combine(cue.StartMs, cue.Text);
    }

    // Emby can allow video playback while its subtitle endpoint stalls and a second
    // video connection is refused. Reuse the original decoder and its read-ahead.
    // sub-lines is a moving snapshot, never evidence that a whole section is complete.
    private async Task TranslateDecodedAsync(PlaybackTrack source, long loadId, byte[] key,
        TranslationSession translation, bool refresh, Action<string> status, CancellationToken ct)
    {
        const int span = 40_000;
        var cache = _app.SubtitleCache;
        var label = SubtitleTranslationDialog.LanguageName(translation.Target);
        var known = new Dictionary<int, Dictionary<SubtitleCue, string>>();
        var identity = new CueIdentity();
        var retained = new HashSet<SubtitleCue>(identity);
        int readyUntil = -1, previous = -1;
        byte[] BucketKey(int index) => SHA256.HashData([.. key, .. "decoded-v1"u8, .. BitConverter.GetBytes(index)]);
        int Bucket(SubtitleCue cue) => cue.StartMs / span;
        string Line(SubtitleCue cue) => known[Bucket(cue)].GetValueOrDefault(cue, "");

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var state = State;
            if (state.LoadId != loadId || TranslationSource(state)?.Id != source.Id) throw new OperationCanceledException();
            int now = SubtitleClock();
            if (state.Seeking || _pendingSeek != null || _dragging ||
                previous >= 0 && now >= previous && now < readyUntil - 9_000)
            {
                await Task.Delay(250, ct);
                continue;
            }
            if (previous >= 0 && (now < previous - 1000 || now > readyUntil + 1000))
            {
                retained.Clear();
                if (TranslationActive) await Engine.ClearTranslationAsync(loadId);
            }
            previous = now;
            var decoded = await Engine.ReadDecodedSubtitlesAsync(loadId, source.Id, ct);
            ct.ThrowIfCancellationRequested();
            retained.RemoveWhere(c => c.EndMs <= now || c.StartMs >= now + span);
            foreach (var cue in decoded)
                if (cue.EndMs > now && cue.StartMs < now + span)
                {
                    retained.Remove(cue);
                    retained.Add(cue);
                }
            var cues = retained.OrderBy(c => c.StartMs).ToArray();
            if (cues.Length == 0)
            {
                // An exhausted translated track would otherwise hide new dialogue.
                if (TranslationActive) await Engine.ClearTranslationAsync(loadId);
                status("正在等待播放中的下一句字幕…");
                await Task.Delay(450, ct);
                continue;
            }

            foreach (int stale in known.Keys.Where(i => Math.Abs(i - now / span) > 1).ToArray()) known.Remove(stale);
            foreach (int index in cues.Select(Bucket).Distinct())
            {
                if (known.ContainsKey(index)) continue;
                var saved = refresh ? null : await cache.ReadAsync(BucketKey(index), ct);
                var entries = known[index] = new(identity);
                if (saved != null)
                    foreach (var (cue, text) in saved.Source.Zip(saved.Translations)) entries[cue] = text;
            }
            var missing = cues.Where(c => Line(c).Length == 0).ToArray();
            if (missing.Length == 0 && TranslationActive && !refresh && readyUntil == cues.Max(c => c.EndMs))
            {
                await Task.Delay(state.Paused ? 800 : 450, ct);
                continue;
            }
            _app.Log.Write(DiagnosticEvent.SubtitleExtractDecoded, loadId, source.Id, source.FfmpegIndex,
                state.Position, count: cues.Length);
            int end = cues.Max(c => c.EndMs);
            bool Relevant() => SubtitleClock() >= now - 1000 && SubtitleClock() < end &&
                (_pendingSeek == null || _pendingSeek.Target * 1000 >= now - 1000 && _pendingSeek.Target * 1000 < end);
            async Task Render(string[] lines, int done, bool partial, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                if (!Relevant()) throw new OperationCanceledException();
                for (int i = 0; i < lines.Length; i++)
                    if (!string.IsNullOrEmpty(lines[i])) known[Bucket(missing[i])][missing[i]] = lines[i];
                TranslationProgress(done, missing.Length);
                if (partial && refresh && TranslationActive) return;
                await ApplySubtitleLinesAsync(loadId, source, cues, cues.Select(Line).ToArray(),
                    translation.Target, partial, token);
            }
            if (missing.Length == 0)
            {
                _app.Log.Write(DiagnosticEvent.TranslationCacheHit, loadId, source.Id, source.FfmpegIndex, now / 1000d);
                if (!await RunSubtitleWindowAsync(token => Render([], 0, false, token), Relevant, ct)) continue;
                status($"{label} · 已使用本地译文 · 跟随播放");
            }
            else
            {
                status($"正在翻译为{label} · 跟随播放 · {missing.Length} 句");
                TranslationProgress(0, 0);
                RefreshSubtitleDrawer();
                async Task Translate(CancellationToken token)
                {
                    if (TranslationActive && !refresh) await Render([], 0, true, token);
                    await translation.TranslateAsync(missing, SubtitleClock,
                        (lines, done, partial) => Render(lines, done, partial, token), token);
                }
                if (!await RunSubtitleWindowAsync(Translate, Relevant, ct))
                {
                    retained.Clear();
                    readyUntil = -1;
                    if (TranslationActive) await Engine.ClearTranslationAsync(loadId);
                    continue;
                }
                try
                {
                    foreach (int index in missing.Select(Bucket).Distinct())
                    {
                        var entries = known[index].OrderBy(x => x.Key.StartMs).ToArray();
                        await cache.WriteAsync(BucketKey(index),
                            new(entries.Select(e => e.Key).ToArray(), entries.Select(e => e.Value).ToArray()), ct);
                    }
                    status($"{label} · 已翻译 · 跟随播放");
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
                {
                    status($"{label} · 已翻译，本地缓存写入失败");
                }
            }
            refresh = false;
            readyUntil = end;
            TranslationProgress(1, 1);
            RefreshSubtitleDrawer();
            await Task.Delay(250, ct);
        }
    }
}
