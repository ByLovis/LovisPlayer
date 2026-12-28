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

    // The selected decoder is the first source for all embedded text tracks.
    // sub-lines is a moving snapshot, never evidence that a whole section is complete.
    private async Task TranslateDecodedAsync(MediaSession media, PlaybackTrack source, long loadId, byte[] key,
        TranslationSession translation, bool refresh, Action<string> status, CancellationToken ct, SubtitleCue[]? external = null)
    {
        const int span = SubtitleSectionSeconds * 1000;
        double duration = State.Duration;
        var buffer = media.HasPlaybackBuffer && duration > 0 && double.IsFinite(duration) ? media.Buffer : null;
        bool legacySections = external == null && media is { IsRemote: true, Ticket: null } && duration > 0 && double.IsFinite(duration);
        var cache = _app.SubtitleCache;
        var label = SubtitleTranslationDialog.LanguageName(translation.Target);
        var known = new Dictionary<int, Dictionary<SubtitleCue, string>>();
        var identity = new CueIdentity();
        var retained = new HashSet<SubtitleCue>(identity);
        int readyUntil = -1, previous = -1;
        bool unavailable = false;
        int scanned = -1, observed = -1;
        long lastChange = 0;
        int Boundary(PlaybackSnapshot current) => buffer == null
            ? (int)Math.Min(int.MaxValue, SubtitleClock() + (long)span)
            : (int)Math.Clamp((current.Cache.BufferedUntil(current.Position, duration) ?? current.Position) * 1000, 0, int.MaxValue);
        byte[] BucketKey(int index) => SHA256.HashData([.. key, .. "decoded-v1"u8, .. BitConverter.GetBytes(index)]);
        int Bucket(SubtitleCue cue) => cue.StartMs / span;
        string Line(SubtitleCue cue) => known[Bucket(cue)].GetValueOrDefault(cue, "");

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var state = State;
            if (state.LoadId != loadId || TranslationSource(state)?.Id != source.Id) throw new OperationCanceledException();
            int now = SubtitleClock();
            if (state.Seeking || _pendingSeek != null || _dragging)
            {
                previous = readyUntil = scanned = -1;
                retained.Clear();
                await Task.Delay(150, ct);
                continue;
            }
            if (previous >= 0 && (now < previous - 1000 || now > previous + 3000 && now >= readyUntil))
            {
                retained.Clear();
                scanned = -1;
                if (TranslationActive) await Engine.ClearTranslationAsync(loadId);
                readyUntil = -1;
            }
            int boundary = Boundary(state);
            if (observed != boundary)
            {
                observed = boundary;
                lastChange = Environment.TickCount64;
            }
            // Coalesce moving boundaries into small batches. A stopped cache
            // (including pause) flushes even the last fraction of a batch.
            bool extend = buffer != null && boundary > scanned && (scanned < 0 ||
                boundary - scanned >= 5_000 || Environment.TickCount64 - lastChange >= 800);
            if (!extend && previous >= 0 && now >= previous && (now < readyUntil - 9_000 ||
                (state.Paused || state.Buffering) && now == previous && now < readyUntil))
            {
                await Task.Delay(250, ct);
                continue;
            }
            previous = now;
            SubtitleCue[] decoded;
            try
            {
                decoded = external ?? await Engine.ReadDecodedSubtitlesAsync(loadId, source.Id, ct);
                unavailable = false;
            }
            catch (Exception error) when (!ct.IsCancellationRequested && error is NotSupportedException or InvalidDataException)
            {
                // A lane switch can briefly expose new text before its events arrive.
                // Confirm an unavailable property once. An empty array is never an error.
                if (!unavailable)
                {
                    unavailable = true;
                    await Task.Delay(150, ct);
                    continue;
                }
                _app.Log.Write(DiagnosticEvent.SubtitleFallback, loadId, source.Id, source.FfmpegIndex,
                    state.Position, error: error);
                return;
            }
            ct.ThrowIfCancellationRequested();
            if (external == null && !_decodedTracks.GetValueOrDefault(source.Id))
            {
                _decodedTracks[source.Id] = true;
                _app.Log.Write(DiagnosticEvent.SubtitleExtractDecoded, loadId, source.Id, source.FfmpegIndex,
                    state.Position, count: decoded.Length);
            }
            // Retain full cues across increments. Only their start must fall
            // inside the player's range. Never send future file dialogue ahead.
            int limit = Math.Max(now + 1, boundary);
            retained.RemoveWhere(c => c.EndMs <= now || c.StartMs >= limit);
            void Merge(SubtitleCue[] lines)
            {
                foreach (var cue in lines)
                {
                    if (cue.EndMs <= now || cue.StartMs >= limit) continue;
                    retained.Remove(cue);
                    retained.Add(cue);
                }
            }
            if (extend && buffer != null)
            {
                // A paused subtitle decoder may expose only the current line.
                // Fill the rest from the same sparse byte store used by speech.
                int start = Math.Max(now, scanned - 2_000);
                if (external == null && _editionId == null && boundary > start + 1)
                {
                    int stop = (int)Math.Min(boundary, start + 90_000L);
                    var started = Environment.TickCount64;
                    try
                    {
                        var extra = await SubtitleReader.ReadBufferedAsync(buffer, source.Id,
                            start / 1000d, (stop - start) / 1000d, ct, source.FfmpegIndex);
                        ct.ThrowIfCancellationRequested();
                        if (State.Seeking || SubtitleClock() < now - 1000 || SubtitleClock() >= stop) continue;
                        Merge(extra);
                        _app.Log.Write(DiagnosticEvent.SubtitleBufferRead, loadId, source.Id, source.FfmpegIndex,
                            start / 1000d, (stop - start) / 1000d, extra.Length, elapsedMs: Environment.TickCount64 - started);
                    }
                    catch (Exception error) when (!ct.IsCancellationRequested &&
                        error is PlaybackBufferMissException or InvalidDataException)
                    {
                        // Keep the primary decoder live. Retry only as the player
                        // receives more bytes, not by asking the server for a copy.
                        _app.Log.Write(DiagnosticEvent.SubtitleBufferWait, loadId, source.Id, source.FfmpegIndex,
                            start / 1000d, (stop - start) / 1000d, error: error);
                    }
                    scanned = stop;
                }
                else scanned = boundary;
            }
            Merge(decoded);
            var cues = retained.OrderBy(c => c.StartMs).ToArray();
            if (cues.Length == 0)
            {
                // An exhausted translated track would otherwise hide new dialogue.
                if (TranslationActive) await Engine.ClearTranslationAsync(loadId);
                status("正在等待播放中的下一句字幕…");
                readyUntil = -1;
                await Task.Delay(state.Paused ? 1000 : 450, ct);
                continue;
            }

            foreach (int stale in known.Keys.Where(i => i < now / span - 1 || i > limit / span + 1).ToArray()) known.Remove(stale);
            foreach (int index in cues.Select(Bucket).Distinct())
            {
                if (known.ContainsKey(index)) continue;
                // Refresh only the visible batch. Other paid lines in the same
                // cache bucket (including earlier dialogue) must survive.
                TranslatedSubtitles? saved;
                try { saved = await cache.ReadAsync(BucketKey(index), ct); }
                catch (InvalidDataException) when (refresh) { saved = null; }
                var entries = known[index] = new(identity);
                if (saved != null)
                    foreach (var (cue, text) in saved.Source.Zip(saved.Translations)) entries[cue] = text;
                // Keep paid translations from the previous range-reader path.
                // Only matching decoded lines can be reused, never a whole assumed interval.
                if (!refresh && legacySections)
                {
                    var previousSection = await cache.ReadAsync(SubtitleSectionKey(key, index, duration), ct);
                    if (previousSection != null)
                        foreach (var (cue, text) in previousSection.Source.Zip(previousSection.Translations))
                            if (Bucket(cue) == index) entries.TryAdd(cue, text);
                }
            }
            var missing = refresh ? cues : cues.Where(c => Line(c).Length == 0).ToArray();
            if (missing.Length == 0 && TranslationActive && !refresh && readyUntil == cues.Max(c => c.EndMs))
            {
                await Task.Delay(state.Paused ? 800 : 450, ct);
                continue;
            }
            int end = cues.Max(c => c.EndMs);
            bool Relevant() => State.LoadId == loadId && TranslationSource(State)?.Id == source.Id &&
                !State.Seeking && !_dragging && SubtitleClock() >= now - 1000 && SubtitleClock() < end &&
                (_pendingSeek == null || (_pendingSeek.Target - _subtitleDelay) * 1000 >= now - 1000 &&
                    (_pendingSeek.Target - _subtitleDelay) * 1000 < end);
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
                    if (!refresh && (TranslationActive || Line(cues[0]).Length > 0))
                        await Render([], 0, true, token);
                    await translation.TranslateAsync(missing, SubtitleClock,
                        (lines, done, partial) => Render(lines, done, partial, token), token);
                }
                if (!await RunSubtitleWindowAsync(Translate, Relevant, ct))
                {
                    retained.Clear();
                    scanned = -1;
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
