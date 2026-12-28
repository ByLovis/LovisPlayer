using System.Security.Cryptography;
using LovisPlayer.Playback;

namespace LovisPlayer.Desktop;

// Interleaved remote subtitles must not force a second download of the movie.
// Decode only the current section plus one ahead, and stop reading while paused.
internal sealed partial class PlayerWindow
{
    private async Task TranslateRemoteAsync(MediaSession media, PlaybackTrack source, long loadId, byte[] key,
        SubtitleTranslationOptions options, string uiLanguage, bool refresh, Action<string> status, CancellationToken ct)
    {
        const int span = 40;
        double duration = State.Duration;
        var edition = _editionId;
        var target = options.Target(uiLanguage);
        var label = SubtitleTranslationDialog.LanguageName(target);
        var sections = new Dictionary<int, TranslatedSubtitles>();
        // Older versions cached an entire interleaved track. Reuse the paid
        // result only where a newer, individually refreshed section is absent.
        var legacy = refresh ? null : await _app.SubtitleCache.ReadAsync(key, ct);
        int failedAhead = -1;
        IReadOnlyDictionary<string, string>? terms = null;
        int Current() => SubtitleClock() / (span * 1000);

        async Task PresentAsync(int index, SubtitleCue[] cues, string[] lines, bool partial, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            // A dialogue crossing a time boundary can occur in both sections.
            var timeline = sections.Where(s => s.Key != index)
                .SelectMany(s => s.Value.Source.Zip(s.Value.Translations))
                .Concat(cues.Zip(lines)).DistinctBy(p => p.First).OrderBy(p => p.First.StartMs).ToArray();
            if (timeline.Length == 0) return;
            await Engine.ApplyTranslationAsync(loadId, source.Id, timeline.Select(p => p.First).ToArray(),
                timeline.Select(p => p.Second).ToArray(), target, token, partial);
        }

        async Task ReadAsync(int index, CancellationToken token)
        {
            double start = index * span, end = Math.Min(duration, start + span);
            var sectionKey = SHA256.HashData([.. key, .. BitConverter.GetBytes(span), .. BitConverter.GetBytes(index),
                .. BitConverter.GetBytes(duration)]);
            var cache = _app.SubtitleCache;
            string range = $"{Format.Time(start)} – {Format.Time(end)}";
            TranslationProgress(0, 0);
            status($"正在读取字幕 · {range}");
            RefreshSubtitleDrawer();
            var result = refresh ? null : await cache.ReadAsync(sectionKey, token);
            if (!refresh && result == null && legacy != null)
            {
                var matches = legacy.Source.Zip(legacy.Translations)
                    .Where(p => p.First.EndMs > start * 1000 && p.First.StartMs < end * 1000).ToArray();
                result = new(matches.Select(p => p.First).ToArray(), matches.Select(p => p.Second).ToArray());
            }
            bool cached = result != null;
            if (result == null)
            {
                options.Validate();
                var cues = await SubtitleReader.ReadWindowAsync(media.Address, source.Id, token, edition, start, end - start);
                token.ThrowIfCancellationRequested();
                if (cues.Length == 0)
                {
                    sections[index] = new([], []);
                    status($"此段没有对白 · {range}");
                    return;
                }
                void Report(int done)
                {
                    TranslationProgress(done, cues.Length);
                    status($"正在翻译为{label} · {range} · {done} / {cues.Length} 句");
                }
                // If playback crosses the boundary while AI is still working,
                // the next section must already be readable in the original language.
                if (index != Current() && TranslationActive)
                    await PresentAsync(index, cues, new string[cues.Length], true, token);
                Report(0);
                async Task Publish(string[] lines, int done)
                {
                    token.ThrowIfCancellationRequested();
                    Report(done);
                    if (!(refresh && TranslationActive))
                        await PresentAsync(index, cues, lines, true, token);
                }
                var translation = await _app.Translator.TranslateProgressiveAsync(options, uiLanguage, cues,
                    options.IncludeContext ? new SubtitleContext(null, terms) : null, SubtitleClock, Publish, token);
                token.ThrowIfCancellationRequested();
                terms = translation.Glossary;
                result = new(cues, translation.Lines);
            }

            if (result.Source.Length == 0)
            {
                sections[index] = result;
                status($"此段没有对白 · {range}");
                return;
            }
            await PresentAsync(index, result.Source, result.Translations, false, token);
            token.ThrowIfCancellationRequested();
            sections[index] = result;
            status($"{label} · {(cached ? "已使用本地译文" : "已翻译")} · {range}");
            if (!cached)
            {
                try { await cache.WriteAsync(sectionKey, result, token); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
                { status($"已显示译文，缓存写入失败 · {range}"); }
            }
        }

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var state = State;
            if (state.LoadId != loadId || TranslationSource(state)?.Id != source.Id) throw new OperationCanceledException();
            int current = Current();
            if (state.Seeking || _dragging || _pendingSeek != null || current * span >= duration - .001)
            {
                await Task.Delay(160, ct);
                continue;
            }
            int next = current;
            if (sections.ContainsKey(current))
            {
                next++;
                if (sections.ContainsKey(next) || failedAhead == next || next * span >= duration - .001 ||
                    state.Paused || state.Buffering)
                {
                    await Task.Delay(220, ct);
                    continue;
                }
            }
            else if (TranslationActive && !refresh)
            {
                await Engine.ClearTranslationAsync(loadId);
                ct.ThrowIfCancellationRequested();
                // The hidden track was removed. Reinstall any previous sections
                // on demand, even if this new window has no dialogue.
                sections.Clear();
            }
            foreach (int stale in sections.Keys.Where(i => Math.Abs(i - current) > 1).ToArray()) sections.Remove(stale);

            using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                var task = ReadAsync(next, read.Token);
                while (!task.IsCompleted)
                {
                    if (await Task.WhenAny(task, Task.Delay(180, ct)) == task) break;
                    int now = Current();
                    if (ct.IsCancellationRequested || (now != next && now != current))
                    {
                        read.Cancel();
                        break;
                    }
                }
                await task;
                read.Token.ThrowIfCancellationRequested();
                refresh = false;
                failedAhead = -1;
                TranslationProgress(1, 1);
                RefreshSubtitleDrawer();
            }
            catch (OperationCanceledException) when (read.IsCancellationRequested && !ct.IsCancellationRequested) { }
            catch (Exception e) when (!ct.IsCancellationRequested && next != current && Current() != next &&
                e is not (OperationCanceledException or OutOfMemoryException))
            {
                // No automatic retry loop. Keep the current section and retry only
                // if the user actually reaches the section that failed.
                failedAhead = next;
                status("后续字幕预读失败，播放到该段时重试。");
                TranslationProgress(1, 1);
                RefreshSubtitleDrawer();
            }
        }
    }
}
