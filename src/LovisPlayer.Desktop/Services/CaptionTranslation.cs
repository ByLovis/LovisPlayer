using System.Security.Cryptography;
using System.Text.Json;

namespace LovisPlayer.Desktop.Services;

// One opted-in recognition session. The dispatcher owns the clock and published
// translations. A worker only ever sees a snapshot of one window of dialogue.
internal sealed class CaptionTranslation(SubtitleTranslator translator, SubtitleTranslationOptions options,
    string uiLanguage, Action<string, bool> status, CancellationToken ct) : IDisposable
{
    private sealed record Window(SpeechLine[] Source, string[] Translations);
    private sealed record Result(string[] Text, IReadOnlyDictionary<string, string>? Terms, bool Cached);
    private readonly Dictionary<int, Window> _windows = [];
    private IReadOnlyDictionary<string, string>? _terms;
    private CancellationTokenSource? _pending;
    private int _reading, _missed;
    private string? _liveSource, _liveText;
    private bool _failed, _disposed;

    private bool Stopped => _disposed || ct.IsCancellationRequested;
    public string? LiveText => Stopped ? null : _liveText;

    public string? Lookup(SpeechLine? line)
    {
        if (Stopped || line == null ||
            !_windows.TryGetValue((int)(line.Start / CaptionCache.WindowSeconds), out var window)) return null;
        int index = Array.IndexOf(window.Source, line);
        return index < 0 ? null : window.Translations[index];
    }

    // The recognizer also prefetches two windows. Never queue a whole film,
    // or submit a second request just because another clock tick arrived.
    public void Update(int current, Func<int, SpeechLine[]?> windowAt, CaptionCache? cache)
    {
        if (Stopped || _failed) return;
        if (_pending != null)
        {
            if (_reading >= current - 1 && _reading <= current + 2) return;
            Pause();
        }
        for (int next = current; next <= current + 2; next++)
        {
            var lines = windowAt(next);
            if (lines == null) return;
            if (lines.Length == 0 || _windows.TryGetValue(next, out var old) &&
                (ReferenceEquals(lines, old.Source) || lines.SequenceEqual(old.Source))) continue;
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
        var pending = _pending;
        _pending = null;
        pending?.Cancel();
    }

    public void Dispose()
    {
        _disposed = true;
        Pause();
        _windows.Clear();
        _terms = null;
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
        var terms = _terms;
        try
        {
            status("正在翻译识别字幕…", false);
            var result = await Task.Run(() => RequestAsync(index, lines, cache, terms, token), token);
            token.ThrowIfCancellationRequested();
            if (options.IncludeContext && result.Terms != null) _terms = result.Terms;
            _missed = 0;
            if (index < 0)
            {
                _liveText = result.Text[0];
                status("已翻译实时字幕", false);
            }
            else
            {
                _windows[index] = new(lines, result.Text);
                if (_windows.Count > 80) _windows.Remove(_windows.Keys.MaxBy(k => Math.Abs(k - index)));
                status(Format.Join(result.Cached ? "已使用本地译文" : "已翻译", Format.Time(lines[^1].End)), false);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (token.IsCancellationRequested) return;
            Fail(error switch
            {
                ServiceException => error.Message,
                OperationCanceledException => "翻译服务响应超时。",
                _ => "无法翻译识别字幕，请检查接口配置与网络。"
            });
        }
        finally { if (_pending == operation) _pending = null; }
    }

    private async Task<Result> RequestAsync(int index, SpeechLine[] lines, CaptionCache? cache,
        IReadOnlyDictionary<string, string>? terms, CancellationToken token)
    {
        // Derive from the protected speech cache's account/media/track identity.
        // Different decodes of the same window can produce different words.
        if (cache != null)
        {
            cache = cache.ForTranslation(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                Schema = "speech-translation-v1",
                Target = options.Target(uiLanguage).ToLowerInvariant(),
                Endpoint = options.ChatEndpoint().AbsoluteUri,
                options.Model,
                options.IncludeContext,
                lines
            })));
            var saved = await cache.ReadAsync(index, token);
            if (saved != null && saved.Length == lines.Length)
                return new(saved.Select(l => l.Text).ToArray(), null, true);
        }

        // No metadata, playback addresses, original audio or cross-item context.
        var cues = lines.Select(l => new SubtitleCue((int)(l.Start * 1000), (int)(l.End * 1000), l.Text)).ToArray();
        var context = options.IncludeContext ? new SubtitleContext(null, terms) : null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(index < 0 ? 4 : CaptionCache.WindowSeconds));
        var result = await translator.TranslateAsync(options, uiLanguage, cues, context, null, deadline.Token);
        deadline.Token.ThrowIfCancellationRequested();
        if (cache != null)
        {
            var translated = lines.Select((line, i) => line with { Text = result.Lines[i] }).ToArray();
            await cache.WriteAsync(index, translated, token);
        }
        return new(result.Lines, result.Glossary, false);
    }
}
