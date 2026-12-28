namespace LovisPlayer.Desktop.Services;

// One opted-in source. Both timed tracks and speech publish on their caller's
// dispatcher. Speech never supplies a media item or a persistent glossary.
internal sealed class TranslationSession(SubtitleTranslator translator, SubtitleTranslationOptions options,
    string uiLanguage, SubtitleCache? cache = null, MediaSession? media = null)
{
    public SubtitleTranslationOptions Options { get; } = options;
    public string UiLanguage { get; } = uiLanguage;
    public string Target => Options.Target(UiLanguage);

    private byte[]? _glossaryKey;
    private IReadOnlyDictionary<string, string>? _terms;
    private bool _initialized;

    public async Task<TranslatedSubtitles> TranslateAsync(SubtitleCue[] cues, Func<int> positionMs,
        Func<string[], int, bool, Task> publish, CancellationToken ct, TimeSpan? timeout = null)
    {
        ct.ThrowIfCancellationRequested();
        if (Options.IncludeContext && !_initialized && media != null && cache != null)
        {
            _glossaryKey = SubtitleCache.GlossaryKey(media.Item, Options, Target);
            if (_glossaryKey != null)
            {
                var saved = await cache.ReadGlossaryAsync(_glossaryKey, ct);
                ct.ThrowIfCancellationRequested();
                _terms = saved;
            }
            _initialized = true;
        }
        var context = Options.IncludeContext ? new SubtitleContext(media?.SubtitleContext(), _terms) : null;
        using var deadline = timeout.HasValue ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
        deadline?.CancelAfter(timeout.GetValueOrDefault());
        var token = deadline?.Token ?? ct;

        Task Partial(string[] lines, int done)
        {
            token.ThrowIfCancellationRequested();
            return publish(lines, done, true);
        }

        var result = await translator.TranslateProgressiveAsync(Options, UiLanguage, cues, context, positionMs, Partial, token);
        deadline?.CancelAfter(Timeout.InfiniteTimeSpan);
        token.ThrowIfCancellationRequested();
        // A rejected track or stale recognition window must not change subsequent prompts.
        await publish(result.Lines, cues.Length, false);
        ct.ThrowIfCancellationRequested();
        if (Options.IncludeContext)
        {
            _terms = result.Glossary;
            if (_glossaryKey != null && cache != null && _terms.Count > 0)
            {
                await cache.WriteGlossaryAsync(_glossaryKey, _terms, ct);
                ct.ThrowIfCancellationRequested();
            }
        }
        return new(cues, result.Lines);
    }
}
