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
    private Button? _refreshWindow;
    private bool _translationReady;
    private bool _drawerBilingual;
    private int? _drawerSourceId;
    private double _translationProgress;
    private int _pairPosition;
    private IReadOnlyList<PlaybackTrack>? _subtitleDrawerTracks;
    private (int? Id, int? Stream) _lastSubtitle;
    private readonly Dictionary<int, bool> _decodedTracks = [];

    private bool TranslationActive => State.Tracks.Any(t => t.Translated && t.Selected);
    // The user selects translation once. mpv may replace its internal memory
    // track many times without changing the user's selection or placement.
    private bool BilingualMode => _translation != null || TranslationActive;

    private static PlaybackTrack? TranslationSource(PlaybackSnapshot state) =>
        state.Tracks.FirstOrDefault(t => t is { Type: "sub", Selected: true, Secondary: false });

    private void UpdateSubtitleTracks(PlaybackSnapshot state)
    {
        var track = TranslationSource(state);
        if (_panel == "sub" && !ReferenceEquals(_subtitleDrawerTracks, state.Tracks))
        {
            bool bilingual = BilingualMode;
            IEnumerable<PlaybackTrack> VisibleTracks(IReadOnlyList<PlaybackTrack> tracks) =>
                tracks.Where(t => t.Type == "sub" && !t.Translated)
                    .Select(t => bilingual ? t with { Selected = false, Secondary = false } : t);
            if (_subtitleDrawerTracks == null || _drawerBilingual != bilingual || _drawerSourceId != track?.Id ||
                !VisibleTracks(_subtitleDrawerTracks).SequenceEqual(VisibleTracks(state.Tracks)))
                RefreshSubtitleDrawer();
            else _subtitleDrawerTracks = state.Tracks;
        }
        if (state.Started && _lastSubtitle != (track?.Id, track?.FfmpegIndex))
        {
            _lastSubtitle = (track?.Id, track?.FfmpegIndex);
            _app.Log.Write(DiagnosticEvent.SubtitleSelected, state.LoadId, track?.Id, track?.FfmpegIndex, state.Position);
        }
        if (_subChosen || _session is not { Item.Streams: { TranslateSubtitle: true, SubtitleIndex: >= 0 } choice } session ||
            !state.Started || !SubtitlesEnabled) return;
        // A server can drop a track, remap indices during transcoding, or add sidecars late.
        // Only send the exact stream selected on the detail page, never an automatic fallback.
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
        _drawerBilingual = BilingualMode;
        _drawerSourceId = TranslationSource(State)?.Id;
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
        if (busy && !_translationReady)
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
            $"{from} → {target}  ·  " + (active ? "译文在上，原文在下" : _session?.HasPlaybackBuffer == true
                ? "按视频缓冲范围翻译，暂停时也会继续" : source.External
                ? "优先使用本地译文" : "优先翻译播放中已读取的字幕");
        _translationStatus = Txt(_translationNote ?? hint, 12.5, _translationFailed ? "Danger" : "Muted", wrap: true);
        _translationStatus.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        _translationStatus.LineHeight = 18;
        _translationStatus.MinHeight = 36;
        AutomationProperties.SetName(_translationStatus, "翻译状态");
        AutomationProperties.SetLiveSetting(_translationStatus, AutomationLiveSetting.Polite);
        Add(_translationStatus.Space(top: 3, bottom: 8));
        if (active && busy && _translationRefresh && !_translationWindowed)
            Option("取消刷新", false, () => { CancelTranslation(); RefreshSubtitleDrawer(); }, Glyph.Close);
        else if (_translationWindowed && busy)
        {
            _refreshWindow = Option("刷新当前片段", false, () =>
            {
                CancelTranslation();
                StartTranslation(refresh: true);
            }, Glyph.Refresh);
            _refreshWindow.IsEnabled = _translationReady;
        }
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
        _translationReady = false;
        _translationWindowed = !source.External || session.HasPlaybackBuffer;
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
        if (done > 0 && total > 1)
            _app.Log.Write(DiagnosticEvent.TranslationProgress, _loadId, count: done);
        _translationProgress = total == 0 ? 0 : 100d * done / total;
        if (_translationProgress >= 100)
        {
            _translationReady = true;
            if (_refreshWindow != null) _refreshWindow.IsEnabled = true;
        }
        if (_translationRing == null) return;
        _translationRing.Visibility = _translationReady ? Visibility.Hidden : Visibility.Visible;
        _translationRing.IsIndeterminate = !_translationReady && done == 0;
        _translationRing.Value = _translationProgress;
    }

    private async Task<SubtitleCue[]> ExtractAsync(DiagnosticEvent path, long loadId, PlaybackTrack source,
        double position, double? duration, Func<RelayResponseInfo, CancellationToken, Task<SubtitleCue[]>> read,
        CancellationToken ct, bool limitWait = false)
    {
        var info = new RelayResponseInfo();
        long start = Environment.TickCount64;
        _app.Log.Write(path, loadId, source.Id, source.FfmpegIndex, position, duration);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (limitWait) deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var cues = await read(info, deadline.Token);
            ct.ThrowIfCancellationRequested();
            _app.Log.Write(DiagnosticEvent.SubtitleExtracted, loadId, source.Id, source.FfmpegIndex,
                position, duration, cues.Length, info.Status, Environment.TickCount64 - start);
            return cues;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            bool expired = deadline.IsCancellationRequested;
            _app.Log.Write(DiagnosticEvent.SubtitleExtractError, loadId, source.Id, source.FfmpegIndex,
                position, duration, status: info.Status, elapsedMs: Environment.TickCount64 - start,
                error: expired ? new TimeoutException() : ex, code: (ex as MpvException)?.ErrorCode);
            if (expired) throw new TimeoutException("等待 Emby 字幕超时。", ex);
            if (info.Status is >= 400 and var status)
                throw new ServiceException($"Emby 无法提供此字幕（HTTP {status}）。", (System.Net.HttpStatusCode)status);
            throw;
        }
    }

    private async Task ApplySubtitleLinesAsync(long loadId, PlaybackTrack source, SubtitleCue[] cues,
        string[] lines, string target, bool partial, CancellationToken ct)
    {
        bool initial = !TranslationActive;
        long started = Environment.TickCount64;
        await Engine.ApplyTranslationAsync(loadId, source.Id, cues, lines, target, ct, partial);
        if (initial && _pairPosition != Math.Clamp(BilingualSubtitleLayout.Position(Settings.SubtitlePosition), 40, 100) &&
            State.LoadId == loadId && !ct.IsCancellationRequested && TranslationActive)
            await ApplyPairPositionAsync(_pairPosition);
        _app.Log.Write(DiagnosticEvent.TranslationApplied, loadId, source.Id, source.FfmpegIndex, State.Position,
            count: partial ? lines.Count(line => !string.IsNullOrEmpty(line)) : lines.Length,
            elapsedMs: Environment.TickCount64 - started);
    }

    private async Task TranslateAsync(MediaSession session, PlaybackTrack source, long loadId, bool refresh,
        CancellationTokenSource operation)
    {
        var ct = operation.Token;
        var options = _app.Settings.SubtitleTranslation;
        string uiLanguage = SubtitleTranslationDialog.UiLanguage(this);
        var translation = new TranslationSession(_app.Translator, options, uiLanguage, _app.SubtitleCache, session);
        string target = translation.Target;
        string label = SubtitleTranslationDialog.LanguageName(target);
        _app.Log.Write(DiagnosticEvent.TranslationStarted, loadId, source.Id, source.FfmpegIndex, State.Position);
        void StatusText(string value)
        {
            if (operation != _translation || ct.IsCancellationRequested || _translationNote == value) return;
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
            var external = source.External ? await ExtractAsync(DiagnosticEvent.SubtitleExtractExternal,
                loadId, source, State.Position, null, (_, token) => Engine.ReadExternalSubtitlesAsync(loadId, source.Id, token), ct) : null;
            var key = await SubtitleCache.KeyAsync(session, source, _editionId, target, external, ct);
            var cache = _app.SubtitleCache;
            var result = refresh ? null : await cache.ReadAsync(key, ct);
            bool cached = result != null;
            if (cached) _app.Log.Write(DiagnosticEvent.TranslationCacheHit, loadId, source.Id, source.FfmpegIndex);
            if (result == null)
            {
                StatusText("正在读取字幕…");
                bool embedded = !source.External && session.Ticket?.Transcoding != true;
                if (embedded && (session.HasPlaybackBuffer || refresh || _decodedTracks.GetValueOrDefault(source.Id, true)))
                {
                    _translationWindowed = true;
                    // This follows playback until canceled. Only an unavailable decoder
                    // returns here. Model errors and empty snapshots never open another stream.
                    await TranslateDecodedAsync(session, source, loadId, key, translation, refresh, StatusText, ct);
                    ct.ThrowIfCancellationRequested();
                    if (operation != _translation || session != _session || State.LoadId != loadId ||
                        TranslationSource(State)?.Id != source.Id) throw new OperationCanceledException();
                    _decodedTracks[source.Id] = false;
                    if (TranslationActive) await Engine.ClearTranslationAsync(loadId);
                    ct.ThrowIfCancellationRequested();
                    _translationWindowed = false;
                }
                if (embedded && session.HasPlaybackBuffer)
                    throw new InvalidDataException("无法从已缓冲的数据中提取此轨道，请使用外挂文字字幕或实时字幕。");
                if (embedded && session is { IsRemote: true, Ticket: null })
                {
                    if (session.HasPlaybackStore)
                        throw new InvalidDataException("无法从当前播放流读取字幕时间轴，请使用外挂文字字幕或实时字幕。");
                    if (!State.Seekable || State.Duration <= 0 || !double.IsFinite(State.Duration))
                        throw new InvalidDataException("无法分段读取此直播源的内封轨道，请使用实时字幕翻译。");
                    _translationWindowed = true;
                    await TranslateRemoteAsync(session, source, loadId, key, translation, refresh, StatusText, ct);
                    return;
                }
                options.Validate();
                var cues = external ?? await ExtractAsync(session.Ticket == null ? DiagnosticEvent.SubtitleExtractFile :
                    DiagnosticEvent.SubtitleExtractEmby, loadId, source, State.Position, null,
                    (info, token) => session.ReadEmbeddedAsync(source, _editionId, token, info), ct, session.Ticket != null);
                if (session.HasPlaybackBuffer && State.Duration > 0)
                {
                    _translationWindowed = true;
                    await TranslateDecodedAsync(session, source, loadId, key, translation, refresh, StatusText, ct, cues);
                    return;
                }
                StatusText($"正在翻译为{label} · 0 / {cues.Length} 句");
                Message($"正在翻译为{label}，优先显示当前对白");
                long published = 0;
                int lastFocus = -1;
                async Task Publish(string[] lines, int done, bool partial)
                {
                    ct.ThrowIfCancellationRequested();
                    TranslationProgress(done, cues.Length);
                    StatusText($"正在翻译为{label} · {done} / {cues.Length} 句");
                    // Keep a known good translation visible during an explicit refresh.
                    if (partial && refresh && TranslationActive) return;
                    int position = SubtitleClock();
                    int focus = Array.FindIndex(cues, c => c.EndMs > position);
                    bool ready = focus >= 0 && lines[focus].Length > 0;
                    // Keep the playhead immediate, pace background swaps without dropping
                    // a completed batch when the following HTTP request is slow.
                    long gap = Environment.TickCount64 - published;
                    if (partial && published != 0 && (!ready || lastFocus == focus) && gap < 250)
                        await Task.Delay(250 - (int)gap, ct);
                    await ApplySubtitleLinesAsync(loadId, source, cues, lines, target, partial, ct);
                    lastFocus = ready ? focus : -1;
                    published = Environment.TickCount64;
                }
                result = await translation.TranslateAsync(cues, SubtitleClock, Publish, ct);
            }
            else await ApplySubtitleLinesAsync(loadId, source, result.Source, result.Translations, target, false, ct);
            ct.ThrowIfCancellationRequested();
            string summary = cached ? "已使用本地译文" : refresh ? "译文已刷新" : "翻译完成并已缓存";
            // A rejected track must not replace the previous cache. A failed disk write,
            // on the other hand, should not prevent playback of a valid translation.
            if (!cached)
            {
                try
                {
                    await cache.WriteAsync(key, result, ct);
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
        catch (OperationCanceledException) when (ct.IsCancellationRequested || session != _session)
        {
            _app.Log.Write(DiagnosticEvent.TranslationCanceled, loadId, source.Id, source.FfmpegIndex);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (operation != _translation || ct.IsCancellationRequested) return;
            _app.Log.Write(DiagnosticEvent.TranslationError, loadId, source.Id, source.FfmpegIndex, State.Position,
                error: error, code: (error as MpvException)?.ErrorCode);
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
