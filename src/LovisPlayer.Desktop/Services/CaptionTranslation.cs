using System.Security.Cryptography;
using System.Text.Json;

namespace LovisPlayer.Desktop.Services;

// The dispatcher owns the clock, in-flight window and displayed translations.
// Speech has no media context. Only explicitly cached transcripts can persist translations.
internal sealed class CaptionTranslation(SubtitleTranslator translator, SubtitleTranslationOptions options,
    string uiLanguage, Action<string, bool> status, CancellationToken ct, DiagnosticLog? log = null, long? loadId = null) : IDisposable
{
    private sealed record Window(SpeechLine[] Source, string[] Translations);
    private sealed record Input(int Index, SpeechLine[] Lines);
    private sealed record Slice(Input Input, CaptionCache? Cache, string[] Prefix, int Offset);
    private readonly TranslationSession _session = new(translator, options, uiLanguage);
    private readonly Dictionary<int, Window> _windows = [];
    private Window? _partial;
    private CancellationTokenSource? _pending;
    private int _reading, _through, _missed, _positionMs, _current, _capacity = CaptionPrefetch.Capacity;
    private long _backgroundAfter;
    private string? _liveSource, _liveText;
    private bool _failed, _disposed;

    private bool Stopped => _disposed || ct.IsCancellationRequested;
    public string? LiveText => Stopped ? null : _liveText;

    public string? Lookup(SpeechLine? line)
    {
        if (Stopped || line == null) return null;
        int key = (int)(line.Start / CaptionCache.WindowSeconds);
        var window = key == _reading && _partial != null ? _partial : _windows.GetValueOrDefault(key);
        if (window == null) return null;
        int index = Array.IndexOf(window.Source, line);
        return index < 0 || string.IsNullOrEmpty(window.Translations[index]) ? null : window.Translations[index];
    }

    // Follow the recognizer's budget. Pause or a low media buffer can shrink
    // that budget without discarding an already-paid request. Seeks call Pause.
    public void Update(int current, Func<int, SpeechLine[]?> windowAt, CaptionCache? cache,
        int ahead = CaptionPrefetch.PausedAhead, int positionMs = 0, double bufferedUntil = double.PositiveInfinity)
    {
        if (Stopped || _failed) return;
        Volatile.Write(ref _positionMs, positionMs);
        _current = current;
        _capacity = Math.Max(CaptionPrefetch.Capacity, ahead + 2);
        if (_pending != null)
        {
            if (_through >= current - 1 && _reading <= current + Math.Max(ahead, CaptionPrefetch.MaxAhead)) return;
            Pause();
        }
        int last = current + Math.Max(ahead, 0);
        for (int next = current; next <= last; next++)
        {
            var lines = windowAt(next);
            if (lines == null) return;
            if (lines.Length > 0 && lines[^1].End > bufferedUntil)
                lines = lines.Where(line => line.End <= bufferedUntil).ToArray();
            if (lines.Length == 0 || _windows.TryGetValue(next, out var old) &&
                (ReferenceEquals(lines, old.Source) || lines.SequenceEqual(old.Source))) continue;
            if (next > current + CaptionPrefetch.PausedAhead && Environment.TickCount64 < _backgroundAfter) return;
            _backgroundAfter = Environment.TickCount64 + CaptionPrefetch.BackgroundIntervalMs;
            // Start the current dialogue immediately. When recognition runs
            // ahead, group only already available lines inside this buffer.
            // Never wait for another window to fill a request.
            var batch = new List<Input> { new(next, lines) };
            if (next > current && double.IsFinite(bufferedUntil))
            {
                int count = lines.Length;
                for (int i = next + 1; i <= Math.Min(last, next + 5); i++)
                {
                    var more = windowAt(i);
                    if (more == null) break;
                    if (more.Length == 0) continue;
                    if (more[^1].End > bufferedUntil || count + more.Length > 24) break;
                    if (_windows.TryGetValue(i, out var ready) && more.SequenceEqual(ready.Source)) continue;
                    batch.Add(new(i, more));
                    count += more.Length;
                }
            }
            _ = TranslateAsync(batch, cache);
            return;
        }
    }

    // A late live translation must never appear over a subsequent utterance.
    // Do not keep sending paid requests indefinitely if none finish in time.
    public void Listen(string? text)
    {
        if (Stopped || _failed || text == _liveSource) return;
        bool behind = _pending != null;
        Pause();
        if (string.IsNullOrWhiteSpace(text)) return;
        if (behind && ++_missed >= 3)
        {
            Fail("翻译速度跟不上播放，请尝试更快的模型。");
            return;
        }
        _liveSource = text;
        _ = TranslateAsync([new(-1, [new(0, 3.5, text)])], null);
    }

    public void Pause()
    {
        _liveSource = _liveText = null;
        _partial = null;
        var pending = _pending;
        _pending = null;
        pending?.Cancel();
    }

    public void Dispose()
    {
        _disposed = true;
        Pause();
        _windows.Clear();
    }

    private void Fail(string reason, Exception? error = null)
    {
        log?.Write(DiagnosticEvent.SpeechTranslationError, loadId, position: _positionMs / 1000d, error: error);
        _failed = true;
        status(reason + " 已暂停翻译，请重新开启。", true);
    }

    private async Task TranslateAsync(List<Input> batch, CaptionCache? cache)
    {
        _reading = batch[0].Index;
        _through = batch[^1].Index;
        using var operation = _pending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = operation.Token;
        try
        {
            status("正在翻译识别字幕…", false);
            var slices = new List<Slice>(batch.Count);
            var cues = new List<SubtitleCue>();
            foreach (var item in batch)
            {
                var (index, lines) = item;
                CaptionCache? destination = null;
                if (cache != null)
                {
                    destination = TranslationCache(cache, lines);
                    var saved = await destination.ReadAsync(index, token);
                    token.ThrowIfCancellationRequested();
                    if (saved != null && saved.Length == lines.Length)
                    {
                        Store(item, saved.Select(l => l.Text).ToArray(), cached: true);
                        continue;
                    }
                }
                // Preserve the translated prefix of a growing final window.
                string[] prefix = [];
                if (index >= 0 && _windows.TryGetValue(index, out var old) && old.Source.Length < lines.Length &&
                    lines.AsSpan(0, old.Source.Length).SequenceEqual(old.Source)) prefix = old.Translations;
                slices.Add(new(item, destination, prefix, cues.Count));
                foreach (var line in lines.Skip(prefix.Length))
                    cues.Add(new((int)(line.Start * 1000), (int)(line.End * 1000), line.Text));
            }
            if (slices.Count == 0) return;
            int Position() => _reading < 0 ? 0 : Volatile.Read(ref _positionMs);
            await _session.TranslateAsync([.. cues], Position, Publish, token,
                _reading < 0 ? TimeSpan.FromSeconds(4) : null);

            async Task Publish(string[] text, int done, bool partial)
            {
                token.ThrowIfCancellationRequested();
                // Keep cache identities, coverage and diagnostics per original
                // recognition window, even when the service handled one batch.
                foreach (var (item, destination, prefix, offset) in slices)
                {
                    if (partial && item.Index != _reading) continue;
                    string[] lines = new string[item.Lines.Length];
                    prefix.CopyTo(lines, 0);
                    Array.Copy(text, offset, lines, prefix.Length, lines.Length - prefix.Length);
                    if (partial)
                    {
                        _partial = new(item.Lines, lines);
                        status($"正在翻译识别字幕 · {done} / {text.Length} 句", false);
                        return;
                    }
                    if (destination != null)
                    {
                        var saved = item.Lines.Select((line, i) => line with { Text = lines[i] }).ToArray();
                        await destination.WriteAsync(item.Index, saved, token);
                        token.ThrowIfCancellationRequested();
                    }
                    Store(item, lines, cached: false);
                }
            }

            void Store(Input item, string[] text, bool cached)
            {
                var (index, lines) = item;
                log?.Write(cached ? DiagnosticEvent.TranslationCacheHit : DiagnosticEvent.SpeechTranslated,
                    loadId, position: index < 0 ? null : index * CaptionCache.WindowSeconds, count: text.Length);
                _missed = 0;
                _partial = null;
                if (index < 0)
                {
                    _liveText = text[0];
                    status("已翻译实时字幕", false);
                    return;
                }
                _windows[index] = new(lines, text);
                while (_windows.Count > _capacity)
                    _windows.Remove(_windows.Keys.MaxBy(k => Math.Abs(k - _current)));
                status(Format.Join(cached ? "已使用本地译文" : "已翻译", Format.Time(lines[^1].End)), false);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (token.IsCancellationRequested) return;
            Fail(error switch
            {
                ServiceException => error.Message,
                OperationCanceledException or TimeoutException => "翻译服务响应超时。",
                _ => "无法翻译识别字幕，请检查接口配置与网络。"
            }, error);
        }
        finally
        {
            if (_pending == operation)
            {
                _pending = null;
                _partial = null;
            }
        }
    }

    private CaptionCache TranslationCache(CaptionCache cache, SpeechLine[] lines)
    {
        // Derive from the protected speech cache's account/media/track identity.
        // Different decodes of the same window can produce different words.
        var config = _session.Options;
        return cache.ForTranslation(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Schema = "speech-translation-v1",
            Target = _session.Target.ToLowerInvariant(),
            Endpoint = config.ChatEndpoint().AbsoluteUri,
            config.Model,
            config.IncludeContext,
            lines
        })));
    }
}
