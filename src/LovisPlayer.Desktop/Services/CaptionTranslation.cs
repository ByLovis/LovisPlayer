using System.Security.Cryptography;
using System.Text.Json;

namespace LovisPlayer.Desktop.Services;

// The dispatcher owns the clock, in-flight window and displayed translations.
// Speech has no media context. Only explicitly cached transcripts can persist translations.
internal sealed class CaptionTranslation(SubtitleTranslator translator, SubtitleTranslationOptions options,
    string uiLanguage, Action<string, bool> status, CancellationToken ct, DiagnosticLog? log = null, long? loadId = null) : IDisposable
{
    private sealed record Window(SpeechLine[] Source, string[] Translations);
    private readonly TranslationSession _session = new(translator, options, uiLanguage);
    private readonly Dictionary<int, Window> _windows = [];
    private Window? _partial;
    private CancellationTokenSource? _pending;
    private int _reading, _missed, _positionMs, _current, _capacity = CaptionPrefetch.Capacity;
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
            if (_reading >= current - 1 && _reading <= current + Math.Max(ahead, CaptionPrefetch.MaxAhead)) return;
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
            _ = TranslateAsync(next, lines, cache);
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
        _ = TranslateAsync(-1, [new(0, 3.5, text)], null);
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

    private void Fail(string reason)
    {
        _failed = true;
        status(reason + " 已暂停翻译，请重新开启。", true);
    }

    private async Task TranslateAsync(int index, SpeechLine[] lines, CaptionCache? cache)
    {
        _reading = index;
        using var operation = _pending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = operation.Token;
        try
        {
            status("正在翻译识别字幕…", false);
            if (cache != null)
            {
                cache = TranslationCache(cache, lines);
                var saved = await cache.ReadAsync(index, token);
                token.ThrowIfCancellationRequested();
                if (saved != null && saved.Length == lines.Length)
                {
                    Store(saved.Select(l => l.Text).ToArray(), cached: true);
                    return;
                }
            }

            // A partial window can grow each time the player buffers more audio.
            // Keep its existing translations and only submit the appended lines.
            int skip = 0;
            if (index >= 0 && _windows.TryGetValue(index, out var existing) && existing.Source.Length < lines.Length &&
                lines.AsSpan(0, existing.Source.Length).SequenceEqual(existing.Source)) skip = existing.Source.Length;
            var cues = lines.Skip(skip).Select(l => new SubtitleCue((int)(l.Start * 1000), (int)(l.End * 1000), l.Text)).ToArray();
            int Position() => index < 0 ? 0 : Volatile.Read(ref _positionMs);
            await _session.TranslateAsync(cues, Position, Publish, token,
                TimeSpan.FromSeconds(index < 0 ? 4 : CaptionCache.WindowSeconds));

            async Task Publish(string[] text, int done, bool partial)
            {
                token.ThrowIfCancellationRequested();
                if (skip > 0) text = [.. _windows[index].Translations, .. text];
                if (partial)
                {
                    // The translator reuses its output array. A partial snapshot must
                    // never count as a completed window after a seek or cancellation.
                    _partial = new(lines, [.. text]);
                    status($"正在翻译识别字幕 · {done + skip} / {lines.Length} 句", false);
                    return;
                }
                if (cache != null)
                {
                    var translated = lines.Select((line, i) => line with { Text = text[i] }).ToArray();
                    await cache.WriteAsync(index, translated, token);
                    token.ThrowIfCancellationRequested();
                }
                Store(text, cached: false);
            }

            void Store(string[] text, bool cached)
            {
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
            });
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
