using System.Windows.Automation;
using LovisPlayer.Playback;

namespace LovisPlayer.Desktop;

internal sealed partial class PlayerWindow
{
    private CancellationTokenSource? _translation;
    private string? _translationNote;
    private bool _translationFailed, _translationRefresh, _translationWindowed;
    private TextBlock? _translationStatus;
    private ProgressRing? _translationRing;
    private double _translationProgress;
    private int _pairPosition;
    private IReadOnlyList<PlaybackTrack>? _subtitleDrawerTracks;

    private bool TranslationActive => State.Tracks.Any(t => t.Translated && t.Selected);
    private static PlaybackTrack? TranslationSource(PlaybackSnapshot state)
    {
        var main = state.Tracks.FirstOrDefault(t => t is { Type: "sub", Selected: true, Secondary: false });
        return main?.Translated == true ? state.Tracks.FirstOrDefault(t => t.Secondary) : main;
    }

    private void UpdateSubtitleTracks(PlaybackSnapshot state)
    {
        if (_panel == "sub" && _subtitleDrawerTracks != state.Tracks) RefreshSubtitleDrawer();
        if (_subChosen || _session is not { Item.Streams: { TranslateSubtitle: true, SubtitleIndex: >= 0 } choice } session ||
            !state.Started || !SubtitlesEnabled) return;
        // A server can drop a track, remap indices during transcoding, or add sidecars late.
        // Only send the exact stream selected on the detail page, never an automatic fallback.
        var track = TranslationSource(state);
        bool external = session.Subtitles.Any(s => s.Index == choice.SubtitleIndex);
        if (external && (track?.External != true || session.SubtitleIndex(track) != choice.SubtitleIndex)) return;
        _subChosen = true;
        if (track == null || session.SubtitleIndex(track) != choice.SubtitleIndex || track.External != external ||
            !external && session.Ticket?.Transcoding == true || !SubtitleCue.IsText(track.Codec))
        {
            Message("所选字幕无法单独翻译，请在字幕列表中选择文字字幕。");
            return;
        }
        StartTranslation();
    }

    private void RefreshSubtitleDrawer()
    {
        if (_panel != "sub" || _closing) return;
        ClearDrawer();
        TrackOptions(true);
    }

    private void TranslationControls()
    {
        _subtitleDrawerTracks = State.Tracks;
        var options = _app.Settings.SubtitleTranslation;
        void Configure()
        {
            var dialog = SubtitleTranslationDialog.Create(_ui, _app);
            if (Prompt(dialog.ShowDialog) == true)
            {
                OnSpeechTranslationConfigured();
                RefreshSubtitleDrawer();
            }
        }
        if (!options.Configured)
        {
            Option("配置 AI 字幕翻译", false, Configure, Glyph.Settings);
            return;
        }

        var source = TranslationSource(State);
        bool active = TranslationActive;
        bool busy = _translation != null;
        string target = SubtitleTranslationDialog.LanguageName(options.Target(SubtitleTranslationDialog.UiLanguage(this)));
        var toggle = Switch(active || busy, enabled =>
        {
            if (enabled) StartTranslation();
            else Run(async () =>
            {
                await LeaveTranslationAsync();
                RefreshSubtitleDrawer();
            });
        });
        AutomationProperties.SetName(toggle, "在线字幕翻译");
        bool supported = source != null && SubtitleCue.IsText(source.Codec) &&
            (source.External || _session?.Ticket?.Transcoding != true);
        toggle.IsEnabled = active || busy || supported && !_loading && State.Loaded;
        var title = Row(Txt("AI 字幕翻译", 14, "Body", true));
        if (busy && _translationProgress < 100)
        {
            _translationRing = new ProgressRing
            {
                Width = 15,
                Height = 15,
                Value = _translationProgress,
                IsIndeterminate = _translationProgress == 0
            };
            title.Children.Add(_translationRing.Space(left: 10));
        }
        var config = Symbol(Glyph.Settings, "配置翻译", Configure, 14);
        config.Visibility = active || busy ? Visibility.Collapsed : Visibility.Visible;
        Add(Sides(Row(title, config.Space(left: 6)), toggle).Space(top: 6));
        string from = source?.Title is { Length: > 0 and <= 32 } text ? text :
            source?.Language is { Length: > 0 } lang ? lang : $"字幕 {source?.Id}";
        string hint = source == null ? "请选择文字字幕，或在「实时字幕」中开启识别和翻译。" :
            !supported ? "请改选 SRT、ASS 或 VTT 等文字字幕，也可在「实时字幕」中翻译对白。" :
            $"{from} → {target}  ·  " + (active ? "译文在上，原文在下" : !source.External && _session is { IsRemote: true, Ticket: null }
                ? "按播放位置分段读取，会增加流量" : "优先使用本地译文");
        _translationStatus = Txt(_translationNote ?? hint, 12.5, _translationFailed ? "Danger" : "Muted", wrap: true);
        AutomationProperties.SetName(_translationStatus, "翻译状态");
        AutomationProperties.SetLiveSetting(_translationStatus, AutomationLiveSetting.Polite);
        Add(_translationStatus.Space(top: 3, bottom: 8));
        if (active && busy && _translationRefresh && !_translationWindowed)
            Option("取消刷新", false, () => { CancelTranslation(); RefreshSubtitleDrawer(); }, Glyph.Close);
        else if (_translationWindowed && busy && _translationProgress >= 100)
            Option("刷新当前片段", false, () =>
            {
                CancelTranslation();
                StartTranslation(refresh: true);
            }, Glyph.Refresh);
        else if (!busy && (active || _translationFailed))
            Option("刷新翻译", false, () => StartTranslation(refresh: true), Glyph.Refresh);
    }

    private void CancelTranslation()
    {
        var pending = _translation;
        _translation = null;
        pending?.Cancel();
        _translationNote = null;
        _translationFailed = false;
    }

    private Task LeaveTranslationAsync()
    {
        bool changing = _translation != null || TranslationActive;
        CancelTranslation();
        _subChosen = true;
        if (Entry.Streams.TranslateSubtitle)
            _items[_index] = Entry with { Streams = Entry.Streams with { TranslateSubtitle = false } };
        // A just-completed apply can already be queued on the native worker.
        return changing ? Engine.ClearTranslationAsync(_loadId) : Task.CompletedTask;
    }

    private void StartTranslation(bool refresh = false)
    {
        if (_closing || _loading || _translation != null || _session is not { } session || _itemLife == null ||
            TranslationSource(State) is not { } source || !SubtitleCue.IsText(source.Codec)) return;
        _subChosen = true;
        var operation = CancellationTokenSource.CreateLinkedTokenSource(_itemLife.Token);
        _translation = operation;
        _translationRefresh = refresh;
        _translationWindowed = false;
        if (!TranslationActive) _pairPosition = Math.Clamp(BilingualSubtitleLayout.Position(Settings.SubtitlePosition), 40, 100);
        _translationFailed = false;
        _translationProgress = 0;
        _translationNote = refresh ? "正在刷新译文…" : "正在检查本地译文…";
        RefreshSubtitleDrawer();
        TrackCleanup(TranslateAsync(session, source, _loadId, refresh, operation));
    }

    private int SubtitleClock() => (int)Math.Clamp((State.Position - _subtitleDelay) * 1000, 0, int.MaxValue);

    private void TranslationProgress(int done, int total)
    {
        _translationProgress = total == 0 ? 0 : 100d * done / total;
        if (_translationRing == null) return;
        _translationRing.IsIndeterminate = done == 0;
        _translationRing.Value = _translationProgress;
    }

    private async Task TranslateAsync(MediaSession session, PlaybackTrack source, long loadId, bool refresh,
        CancellationTokenSource operation)
    {
        var ct = operation.Token;
        var options = _app.Settings.SubtitleTranslation;
        string uiLanguage = SubtitleTranslationDialog.UiLanguage(this);
        string target = options.Target(uiLanguage);
        string label = SubtitleTranslationDialog.LanguageName(target);
        void StatusText(string value)
        {
            if (operation != _translation || ct.IsCancellationRequested) return;
            _translationNote = value;
            if (_translationStatus != null) _translationStatus.Text = value;
        }
        try
        {
            if (!SubtitlesEnabled)
            {
                session.EnableSubtitlesForItem();
                await ShowSubtitlesAsync(true);
            }
            var external = source.External ? await Engine.ReadExternalSubtitlesAsync(loadId, source.Id, ct) : null;
            var key = await SubtitleCache.KeyAsync(session, source, _editionId, target, external, ct);
            var cache = _app.SubtitleCache;
            if (!source.External && session is { IsRemote: true, Ticket: null })
            {
                if (!State.Seekable || State.Duration <= 0)
                    throw new InvalidDataException("无法分段读取此直播源的内封轨道，请使用实时字幕翻译。");
                _translationWindowed = true;
                await TranslateRemoteAsync(session, source, loadId, key, options, uiLanguage, refresh, StatusText, ct);
                return;
            }
            var result = refresh ? null : await cache.ReadAsync(key, ct);
            bool cached = result != null;
            byte[]? glossaryKey = null;
            IReadOnlyDictionary<string, string>? updatedTerms = null;
            if (result == null)
            {
                options.Validate();
                StatusText("正在读取字幕…");
                var cues = external ?? await session.ReadEmbeddedAsync(source, _editionId, ct);
                StatusText($"正在翻译为{label} · 0 / {cues.Length} 句");
                Message($"正在翻译为{label}，优先显示当前对白");
                glossaryKey = SubtitleCache.GlossaryKey(session.Item, options, target);
                var glossary = glossaryKey == null ? null : await cache.ReadGlossaryAsync(glossaryKey, ct);
                var context = options.IncludeContext ? new SubtitleContext(session.SubtitleContext(), glossary) : null;
                long published = 0;
                int lastFocus = -1;
                async Task Publish(string[] lines, int done)
                {
                    ct.ThrowIfCancellationRequested();
                    TranslationProgress(done, cues.Length);
                    StatusText($"正在翻译为{label} · {done} / {cues.Length} 句");
                    // Keep a known good translation visible during an explicit refresh.
                    if (refresh && TranslationActive) return;
                    int position = SubtitleClock();
                    int focus = Array.FindIndex(cues, c => c.EndMs > position);
                    bool ready = focus >= 0 && lines[focus].Length > 0;
                    // Keep the playhead immediate, pace background swaps without dropping
                    // a completed batch when the following HTTP request is slow.
                    long gap = Environment.TickCount64 - published;
                    if (published != 0 && (!ready || lastFocus == focus) && gap < 250)
                        await Task.Delay(250 - (int)gap, ct);
                    await Engine.ApplyTranslationAsync(loadId, source.Id, cues, lines, target, ct, partial: true);
                    lastFocus = ready ? focus : -1;
                    published = Environment.TickCount64;
                }
                var translation = await _app.Translator.TranslateProgressiveAsync(options, uiLanguage, cues, context,
                    SubtitleClock, Publish, ct);
                ct.ThrowIfCancellationRequested();
                result = new(cues, translation.Lines);
                updatedTerms = translation.Glossary;
            }
            ct.ThrowIfCancellationRequested();
            await Engine.ApplyTranslationAsync(loadId, source.Id, result.Source, result.Translations, target, ct);
            ct.ThrowIfCancellationRequested();
            string summary = cached ? "已使用本地译文" : refresh ? "译文已刷新" : "翻译完成并已缓存";
            // A rejected track must not replace the previous cache. A failed disk write,
            // on the other hand, should not prevent playback of a valid translation.
            if (!cached)
            {
                try
                {
                    await cache.WriteAsync(key, result, ct);
                    if (glossaryKey != null && updatedTerms is { Count: > 0 })
                        await cache.WriteGlossaryAsync(glossaryKey, updatedTerms, ct);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
                {
                    summary = "已显示译文，但本地缓存写入失败";
                }
            }
            ct.ThrowIfCancellationRequested();
            StatusText($"{label} · {summary} · {result.Source.Length} 句");
            Message($"{summary} · {label}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || session != _session) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (operation != _translation || ct.IsCancellationRequested) return;
            if (_translationWindowed && TranslationActive)
            {
                // A partial time window must never hide the source for the rest of the movie.
                try { await Engine.ClearTranslationAsync(loadId); }
                catch (Exception) when (ct.IsCancellationRequested || session != _session) { return; }
                if (_translation != operation || ct.IsCancellationRequested) return;
            }
            _translationFailed = true;
            string reason = error is OperationCanceledException ? "字幕轨道已切换。" : Failure(error);
            StatusText(reason);
            Message((refresh && TranslationActive ? "刷新失败，保留原译文。 " : "翻译失败。 ") + reason);
        }
        finally
        {
            operation.Dispose();
            if (_translation == operation)
            {
                _translation = null;
                RefreshSubtitleDrawer();
            }
        }
    }
}
