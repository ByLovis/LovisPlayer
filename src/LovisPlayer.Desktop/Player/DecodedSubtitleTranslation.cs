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

    // The player and the read-only buffered demuxer can report slightly
    // different timestamps and line breaks for the same subtitle packet.
    // Tolerance is deliberately not a hash equality (it is not transitive).
    private static bool SameDialogue(SubtitleCue a, SubtitleCue b) =>
        Math.Abs(a.StartMs - b.StartMs) <= 150 &&
        Math.Min(a.EndMs, b.EndMs) - Math.Max(a.StartMs, b.StartMs) >=
            Math.Min(a.EndMs - a.StartMs, b.EndMs - b.StartMs) / 2d &&
        SubtitleCue.NormalizeText(a.Text) == SubtitleCue.NormalizeText(b.Text);

    private static SubtitleCue[] MergeDialogue(SubtitleCue[] retained, SubtitleCue[] buffered,
        SubtitleCue[] decoded, int now, int limit)
    {
        // Index a short time neighbourhood, not all the preceding lines of
        // a feature-length external subtitle. Prefer live decoder timestamps.
        var groups = new Dictionary<int, List<SubtitleCue>>();
        foreach (var cue in retained.Concat(buffered).Concat(decoded))
        {
            if (cue.EndMs <= now || cue.StartMs >= limit) continue;
            int bucket = cue.StartMs / 200;
            for (int i = bucket - 1; i <= bucket + 1; i++)
            {
                if (!groups.TryGetValue(i, out var nearby)) continue;
                int match = nearby.FindIndex(c => SameDialogue(c, cue));
                if (match < 0) continue;
                nearby.RemoveAt(match);
                break;
            }
            if (!groups.TryGetValue(bucket, out var lines)) groups[bucket] = lines = [];
            lines.Add(cue);
        }
        return groups.Values.SelectMany(c => c).OrderBy(c => c.StartMs).ToArray();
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
        SubtitleCue[] retained = [], presented = [];
        // A large video buffer can cover an entire episode. Keep translating
        // to that boundary, but only typeset the next 90 seconds at a time.
        const int renderSpan = 90_000;
        int readyUntil = -1, previous = -1;
        bool unavailable = false;
        int scanned = -1, observed = -1;
        long lastChange = 0, restart = -1, waitForByte = -1;
        bool report = true;
        void ResetWindow()
        {
            previous = readyUntil = scanned = observed = -1;
            waitForByte = -1;
            retained = presented = [];
            report = true;
        }
        int Boundary(PlaybackSnapshot current) => buffer == null
            ? (int)Math.Min(int.MaxValue, SubtitleClock() + (long)span)
            : (int)Math.Clamp((current.Cache.BufferedUntil(current.Position, duration) ?? current.Position) * 1000, 0, int.MaxValue);
        byte[] BucketKey(int index) => SHA256.HashData([.. key, .. "decoded-v1"u8, .. BitConverter.GetBytes(index)]);
        int Bucket(SubtitleCue cue) => cue.StartMs / span;
        string Line(SubtitleCue cue)
        {
            var entries = known[Bucket(cue)];
            if (entries.TryGetValue(cue, out var line)) return line;
            foreach (var pair in entries)
                if (SameDialogue(cue, pair.Key)) return pair.Value;
            return "";
        }

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var state = State;
            if (state.LoadId != loadId || TranslationSource(state)?.Id != source.Id) throw new OperationCanceledException();
            int now = SubtitleClock();
            if (state.Seeking || _pendingSeek != null || _dragging)
            {
                ResetWindow();
                await Task.Delay(150, ct);
                continue;
            }
            if (restart != state.RestartCount || previous >= 0 && now < previous - 1000) ResetWindow();
            restart = state.RestartCount;
            bool Relevant() => State.LoadId == loadId && State.RestartCount == restart &&
                TranslationSource(State)?.Id == source.Id && !State.Seeking && !_dragging &&
                _pendingSeek == null && SubtitleClock() >= now - 1000;
            int boundary = Boundary(state);
            if (observed != boundary)
            {
                observed = boundary;
                lastChange = Environment.TickCount64;
            }
            // Coalesce moving boundaries into small batches. A stopped cache
            // (including pause) flushes even the last fraction of a batch.
            bool retry = buffer != null && waitForByte >= 0 && buffer.Contains(waitForByte);
            int step = readyUntil - now > 8_000 ? 12_000 : 3_000;
            bool extend = buffer != null && (retry || boundary > scanned && (scanned < 0 ||
                boundary - scanned >= step || Environment.TickCount64 - lastChange >= 800));
            // A far-future event does not imply full coverage. In a gap, keep
            // checking the live decoder, including when old shared bytes have rolled out.
            bool covered = now < readyUntil - 9_000 &&
                (external != null || presented.Any(c => c.StartMs <= now && now < c.EndMs));
            if (!extend && previous >= 0 && now >= previous && (covered ||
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
            // Feed a large preloaded track to the translator incrementally.
            // Leave the remaining range eligible even while paused.
            int limit = (int)Math.Min(Math.Max((long)now + 1, boundary), Math.Max(scanned, (long)now) + renderSpan);
            SubtitleCue[] buffered = [];
            if (extend && buffer != null)
            {
                // A paused subtitle decoder may expose only the current line.
                // Fill the rest from the same sparse byte store used by speech.
                int start = retry ? now : Math.Max(now, scanned - 2_000);
                waitForByte = -1;
                if (external == null && _editionId == null && boundary > start + 1 &&
                    !decoded.Any(c => c.StartMs < boundary && c.EndMs >= boundary - 200))
                {
                    int stop = (int)Math.Min(boundary, start + 90_000L);
                    var started = Environment.TickCount64;
                    try
                    {
                        var extra = await SubtitleReader.ReadBufferedAsync(buffer, source.Id,
                            start / 1000d, (stop - start) / 1000d, ct, source.FfmpegIndex);
                        ct.ThrowIfCancellationRequested();
                        if (!Relevant()) continue;
                        buffered = extra;
                        _app.Log.Write(DiagnosticEvent.SubtitleBufferRead, loadId, source.Id, source.FfmpegIndex,
                            start / 1000d, (stop - start) / 1000d, extra.Length, elapsedMs: Environment.TickCount64 - started);
                    }
                    catch (Exception error) when (!ct.IsCancellationRequested &&
                        error is PlaybackBufferMissException or InvalidDataException)
                    {
                        // Keep the primary decoder live. Retry only as the player
                        // receives more bytes, not by asking the server for a copy.
                        if (error is PlaybackBufferMissException miss && !buffer.Contains(miss.Offset))
                            waitForByte = miss.Offset;
                        _app.Log.Write(DiagnosticEvent.SubtitleBufferWait, loadId, source.Id, source.FfmpegIndex,
                            start / 1000d, (stop - start) / 1000d, elapsedMs: Environment.TickCount64 - started, error: error);
                    }
                    scanned = stop;
                }
                else scanned = limit;
            }
            if (!Relevant()) continue;
            var cues = retained = MergeDialogue(external == null ? retained : [], buffered, decoded, now, limit);
            if (cues.Length == 0)
            {
                // Keep the original decoder as the hidden secondary. Silence
                // expires the ASS events naturally, without a track switch.
                if (!_translationReady) status("正在等待播放中的下一句字幕…");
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
            long renderEnd = readyUntil > now + 30_000L ? readyUntil : (long)now + renderSpan;
            var visible = cues.TakeWhile(c => c.StartMs < Math.Max(renderEnd, (long)cues[0].StartMs + 1)).ToArray();
            // A shorter snapshot or a line-wrap revision must not evict
            // still-valid events that already cover this part of the film.
            bool unchanged = TranslationActive && !refresh && visible.All(c =>
                presented.Any(p => Math.Abs(p.EndMs - c.EndMs) <= 150 && SameDialogue(p, c)));
            if (missing.Length == 0 && unchanged)
            {
                await Task.Delay(state.Paused ? 800 : 450, ct);
                continue;
            }
            int end = visible.Max(c => c.EndMs);
            bool onlyAhead = unchanged && missing.All(c => c.StartMs > visible[^1].StartMs);
            async Task Render(string[] lines, int done, bool partial, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                if (!Relevant()) throw new OperationCanceledException();
                for (int i = 0; i < lines.Length; i++)
                    if (!string.IsNullOrEmpty(lines[i])) known[Bucket(missing[i])][missing[i]] = lines[i];
                TranslationProgress(done, missing.Length);
                // Keep late answers for the cache. A future batch can usually
                // be published atomically while the previous track covers now.
                if (onlyAhead || SubtitleClock() >= end || partial && TranslationActive &&
                    (refresh || readyUntil > SubtitleClock() + 4_000 &&
                        !missing.Any(c => c.StartMs <= SubtitleClock() && SubtitleClock() < c.EndMs))) return;
                await ApplySubtitleLinesAsync(loadId, source, visible, visible.Select(Line).ToArray(),
                    translation.Target, partial, token);
                presented = visible;
            }
            if (missing.Length == 0)
            {
                _app.Log.Write(DiagnosticEvent.TranslationCacheHit, loadId, source.Id, source.FfmpegIndex, now / 1000d);
                if (!await RunSubtitleWindowAsync(token => Render([], 0, false, token), Relevant, ct)) continue;
                if (report) status($"{label} · 已使用本地译文 · 跟随播放");
            }
            else
            {
                if (!_translationReady) status($"正在翻译为{label} · 跟随播放 · {missing.Length} 句");
                TranslationProgress(0, 0);
                async Task Translate(CancellationToken token)
                {
                    // Publish a fallback only when the viewer needs it now.
                    // Do not reinstall the whole track for pending future cues.
                    if (!refresh && (TranslationActive
                        ? missing.Any(c => c.StartMs <= SubtitleClock() && SubtitleClock() < c.EndMs)
                        : Line(cues[0]).Length > 0))
                        await Render([], 0, true, token);
                    await translation.TranslateAsync(missing, SubtitleClock,
                        (lines, done, partial) => Render(lines, done, partial, token), token);
                }
                if (!await RunSubtitleWindowAsync(Translate, Relevant, ct))
                {
                    ResetWindow();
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
                    if (report) status($"{label} · 已翻译 · 跟随播放");
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
                {
                    status($"{label} · 已翻译，本地缓存写入失败");
                }
            }
            refresh = false;
            readyUntil = end;
            _app.Log.Write(DiagnosticEvent.TranslationWindowReady, loadId, source.Id, source.FfmpegIndex,
                now / 1000d, (cues.Max(c => c.EndMs) - now) / 1000d, cues.Length);
            TranslationProgress(1, 1);
            report = false;
            await Task.Delay(250, ct);
        }
    }
}
