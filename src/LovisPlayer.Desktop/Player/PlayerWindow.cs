using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows.Interop;
using System.Windows.Shell;
using LovisPlayer.Playback;

namespace LovisPlayer.Desktop;

internal sealed partial class PlayerWindow : Window
{
    private const double ResizeGrip = 6;
    internal event Action? Leaving;
    private readonly PlayerServices _app;
    private readonly List<PlayItem> _items;
    private readonly VideoHost _host = new();
    private readonly PlayerOverlay _ui = new();
    private readonly PlaybackTaskbar _taskbar;
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(120) };
    private readonly DispatcherTimer _displayTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly DispatcherTimer _click = new(DispatcherPriority.Background);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly SemaphoreSlim _transition = new(1, 1);
    private readonly List<Task> _finalTasks = [];
    private CancellationTokenSource? _itemLife;
    private MpvPlayer? _mpv;
    private VideoGlass? _videoGlass;
    private MediaSession? _session;
    private SkipController? _skips;
    private SkipCue? _cue;
    private int? _editionId;
    private IReadOnlyList<PlaybackChapter> _lastChapters = [];
    private ChapterTimeline _chapters = ChapterTimeline.Empty;
    private PlaybackEnd? _pendingEnd;
    private TaskCompletionSource? _prompt;
    private bool _closeAfterPrompt;
    private int _openingMedia;
    private double _retryAt;
    private bool _loading = true, _error, _closing, _closed, _completed, _warning;
    private bool _dragging => _ui.Timeline.IsScrubbing;
    private bool _updating;
    private readonly WindowBounds _bounds;
    private bool _fullscreen => _bounds.FullScreen;
    private PendingSeek? _pendingSeek;
    private double _volumeUntil;
    private int _index;
    private long _loadId;
    private double _messageUntil, _duration, _nextDiagnostics;
    private double _shownSpeed = double.NaN;
    private (double Position, double Duration)? _timeLabel;
    private string? _panel;
    private nint _hwnd, _overlayHwnd;
    private PlaybackOptions Settings => _app.Settings.Player;
    private DanmakuOptions Comments => _app.Settings.Danmaku;
    internal bool VideoGlassCooling => _videoGlass?.Cooling == true;
    internal PlaybackSnapshot State => _mpv?.Snapshot is { } state ? _session?.WithDiskCache(state) ?? state : new();
    private PlayItem Entry => _items[_index];
    private double Now => _clock.Elapsed.TotalSeconds;
    private MpvPlayer Engine => _mpv ?? throw new OperationCanceledException();
    private static string Number(double n) => n.ToString("0.####", CultureInfo.InvariantCulture);

    public PlayerWindow(PlayerServices app, IReadOnlyList<PlayItem> items, int index)
    {
        _app = app;
        LiquidGlass.Configure(_ui, app.Settings.Appearance);
        // Both video and transport windows receive hotkeys. Text entry lives in independent dialogs.
        InputMethod.SetIsInputMethodEnabled(this, false);
        InputMethod.SetIsInputMethodEnabled(_ui, false);
        _items = items.ToList();
        _index = index;
        _taskbar = new(() => Change(_index - 1), TogglePause, () => Change(_index + 1));
        TaskbarItemInfo = _taskbar.Info;
        RefreshTaskbar();
        Style = (Style)Application.Current.FindResource(typeof(Window));
        WindowStyle = WindowStyle.None;
        Background = Brushes.Black;
        Title = Entry.Title + " · LovisPlayer";
        Topmost = Settings.AlwaysOnTop;
        MinWidth = 352;
        MinHeight = 214;
        _bounds = new(this);
        Content = _host;
        WindowChrome.SetWindowChrome(this, new() { CaptionHeight = 0, CornerRadius = Corners.ChromeRadius, ResizeBorderThickness = new(ResizeGrip), GlassFrameThickness = new(0), UseAeroCaptionButtons = false });
        Loaded += OnLoaded;
        Closing += OnClosing;
        StateChanged += (_, _) => Reposition();
        DpiChanged += (_, _) => Dispatcher.InvokeAsync(Reposition);
        _ui.SizeChanged += (_, _) => { _ui.Adapt(); PositionPreview(); };
        _ui.LayerRoot.SizeChanged += (_, _) => FitOverlayCorners();
        _ui.Drawer.IsVisibleChanged += (_, _) => _ui.Adapt();
        _ui.Bottom.IsVisibleChanged += (_, _) => RefreshNetworkBadge();
        _ui.Closing += (_, e) =>
        {
            if (!_closed)
            {
                e.Cancel = true;
                if (!_closing) Close();
            }
        };
        _timer.Tick += (_, _) => Tick();
        _displayTimer.Tick += (_, _) =>
        {
            _displayTimer.Stop();
            if (_mpv != null && !_closing) Run(() => Engine.RefreshDisplayAsync());
        };
        WireControls();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        // Raising SourceInitialized can reenter Loaded through WindowChrome.
        _hwnd = new WindowInteropHelper(this).Handle;
        _bounds.Attach(_hwnd);
        base.OnSourceInitialized(e);
        HwndSource.FromHwnd(_hwnd)?.AddHook(WindowMessage);
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        _ui.Owner = this;
        _ui.Left = Left;
        _ui.Top = Top;
        _ui.Width = ActualWidth;
        _ui.Height = ActualHeight;
        _ui.ShowActivated = ShowActivated;
        _ui.Show();
        _overlayHwnd = new WindowInteropHelper(_ui).Handle;
        WindowBounds.SuppressSystemFrame(_overlayHwnd);
        HwndSource.FromHwnd(_overlayHwnd)?.AddHook(OverlayMessage);
        if (_host.Handle == 0)
        {
            Status("视频窗口创建失败，请重新打开播放器。", true);
            _ui.Retry.IsEnabled = false;
            return;
        }
        _mpv = new MpvPlayer(_host.Handle, Settings, Path.Combine(_app.Store.DirectoryPath, "gpu-cache"));
        _videoGlass = new VideoGlass(_ui, _mpv);
        _mpv.Ended += PlaybackEnded;
        _ui.Danmaku.CompositionWindow = _hwnd;
        _ui.Danmaku.ReadSnapshot = () => _loading || _closing || _error || _pendingSeek != null ? null : _mpv?.Snapshot;
        _ui.Danmaku.ApplyOptions(Comments);
        _updating = true;
        _ui.Volume.Value = Settings.Volume;
        _updating = false;
        Reposition();
        if (Settings.AlwaysOnTop) SetPinned(true, remember: false);
        else if (Settings.FullScreen) ToggleFullScreen();
        _timer.Start();
        Reveal();
        Change(_index);
    }

    private nint WindowMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        ObserveActivation(message, wParam, lParam);
        const int wmWindowPosChanged = 0x0047, wmSysCommand = 0x0112;
        if (message == wmSysCommand && (_fullscreen || _pinned) && WindowState != WindowState.Minimized && !_closing)
        {
            const int scSize = 0xF000, scMove = 0xF010, scMaximize = 0xF030, scRestore = 0xF120;
            int command = (int)wParam & 0xFFF0;
            // A pin accepts native sizing and dragging, but maximizing would break its aspect.
            handled = command == scMaximize || _fullscreen && command is scSize or scMove or scRestore;
            if (_fullscreen && command == scRestore) ToggleFullScreen();
            if (handled) return 0;
        }
        // WPF SizeChanged can lag a native move or a single physical-pixel change.
        if (message == wmWindowPosChanged && !_closing && _host.PositionControls(_overlayHwnd))
            QueueDisplayRefresh();
        if (message is 0x007E or 0x02E0 or 0x001A) QueueDisplayRefresh();
        return _host.IdleBrush(message, lParam, ref handled);
    }

    private nint OverlayMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        ObserveActivation(message, wParam, lParam);
        // The HUD paints the entire client. Pass only actual sizing hits through to
        // the video owner on this UI thread, including when it is on a left-hand monitor.
        const int htTransparent = -1;
        if (message != VideoHost.NcHitTest || _closing || _fullscreen || WindowState != WindowState.Normal ||
            ResizeMode is ResizeMode.NoResize or ResizeMode.CanMinimize) return 0;
        long packed = lParam.ToInt64();
        var point = _ui.PointFromScreen(new Point(unchecked((short)packed), unchecked((short)(packed >> 16))));
        // Skip the owner hit test in the interior. Its WindowChrome has the final say
        // on the exact physical-pixel boundary at fractional DPI.
        const double edge = ResizeGrip + 1;
        if (point.X > edge && point.Y > edge && point.X < _ui.ActualWidth - edge && point.Y < _ui.ActualHeight - edge)
            return 0;
        if (!VideoHost.IsResizeHit(_hwnd, lParam)) return 0;

        // On short windows the topmost pixels of the buttons overlap the sizing area.
        for (var node = _ui.InputHitTest(point) as Visual; node != null; node = VisualTreeHelper.GetParent(node) as Visual)
            if (node is Button or Slider) return 0;
        handled = true;
        return htTransparent;
    }

    private void QueueDisplayRefresh()
    {
        _displayTimer.Stop();
        if (!_closing) _displayTimer.Start();
    }

    private void FitOverlayCorners()
    {
        // The transparent HUD has its own HWND. Leave the native video
        // swapchain rectangular and clip only the matching overlay surface.
        var root = _ui.LayerRoot;
        if (_fullscreen || WindowState == WindowState.Maximized)
        {
            root.Clip = null;
            return;
        }
        var rect = new Rect(root.RenderSize);
        if (root.Clip is RectangleGeometry previous && previous.Rect == rect) return;
        var clip = new RectangleGeometry(rect, Corners.Window, Corners.Window);
        clip.Freeze();
        root.Clip = clip;
    }

    private void Reposition()
    {
        if (_closing || _overlayHwnd == 0 || WindowState == WindowState.Minimized) return;
        FitOverlayCorners();
        bool restore = WindowState == WindowState.Maximized || _fullscreen;
        _ui.Maximize.Content = restore ? "\uE923" : "\uE922";
        _ui.Full.Content = _fullscreen ? Glyph.Restore : Glyph.Full;
        string fullLabel = _fullscreen ? "退出全屏" : "全屏";
        string maxLabel = _fullscreen ? fullLabel : restore ? "还原" : "最大化";
        _ui.Maximize.ToolTip = maxLabel;
        _ui.Full.ToolTip = fullLabel + "  F";
        System.Windows.Automation.AutomationProperties.SetName(_ui.Maximize, maxLabel);
        System.Windows.Automation.AutomationProperties.SetName(_ui.Full, fullLabel);
        _host.PositionControls(_overlayHwnd);
        QueueDisplayRefresh();
    }

    private void ToggleFullScreen()
    {
        if (_pinned)
        {
            SetPinned(false);
            if (_fullscreen) return;
        }
        ClosePanel();
        _bounds.ToggleFullScreen();
        Reposition();
        Reveal();
    }

    private void Change(int index, bool finished = false, bool retry = false)
    {
        if (_closing || _prompt != null || index < 0 || index >= _items.Count) return;
        _videoGlass?.Sync(null);
        SamplePosition();
        if (_preload != null && !_preload.Matches(_items[index])) EndPreload();
        CancelTranslation();
        _itemLife?.Cancel();
        _itemLife?.Dispose();
        _itemLife = new CancellationTokenSource();
        _loading = true;
        _error = _warning = _subChosen = false;
        _index = index;
        _completed |= finished;
        if (!retry) _retryAt = 0;
        _pendingEnd = null;
        CancelSurfacePress();
        _pendingSeek = null;
        _ui.Timeline.CancelGesture();
        _ui.Timeline.IsEnabled = false;
        _ui.Volume.CancelGesture();
        _editionId = null;
        _lastChapters = [];
        _chapters = ChapterTimeline.Empty;
        _ui.Skip.Visibility = Visibility.Collapsed;
        _ui.Message.Visibility = Visibility.Collapsed;
        ResetSpeech();
        ResetComments();
        _ui.Timeline.Value = 0;
        ResetTelemetry();
        _timeLabel = null;
        _ui.Position.Text = "00:00 / 00:00";
        _ui.NameLabel.Text = Entry.Title;
        Title = Entry.Title + " · LovisPlayer";
        _ui.Previous.IsEnabled = index > 0;
        _ui.Next.IsEnabled = index < _items.Count - 1;
        _duration = 0;
        _skips = null;
        DrawMarks();
        _cue = null;
        _loadId = 0;
        ClosePanel();
        Status("正在打开影片…");
        Reveal();
        _ = LoadAsync(Entry, _itemLife.Token);
    }

    private async Task<(MediaSession Session, double Start)> OpenEntryAsync(PlayItem entry, CancellationToken ct)
    {
        var ready = EndPreload(entry);
        while (true)
        {
            try
            {
                var session = ready ?? new MediaSession(_app, entry);
                _session = session;
                if (ready == null) await session.PrepareAsync(ct);
                ct.ThrowIfCancellationRequested();
                _items[_index] = session.Item with { Restart = false };
                _ui.NameLabel.Text = Entry.Title;
                Title = Entry.Title + " · LovisPlayer";
                var start = _retryAt > 0 ? _retryAt : session.ResumeAt;
                if (session.IsRemote)
                {
                    _networkRate = new(Now);
                    RefreshNetworkBadge();
                }
                if (!_pinned && _videoGlass != null) await _videoGlass.PrepareAsync();
                ct.ThrowIfCancellationRequested();
                await LoadMediaAsync(session, start, ct);
                ct.ThrowIfCancellationRequested();
                return (session, start);
            }
            catch (Exception e) when (ready != null && !ct.IsCancellationRequested && e is not OutOfMemoryException)
            {
                // The server may have expired a signed link since the previous episode.
                // Obtain a fresh playback ticket once, without publishing a failed start.
                ready = null;
                _pendingEnd = null;
                await ReleaseItemAsync(false);
                ct.ThrowIfCancellationRequested();
            }
        }
    }

    private async Task LoadAsync(PlayItem entry, CancellationToken ct)
    {
        await _transition.WaitAsync();
        try
        {
            ct.ThrowIfCancellationRequested();
            await ReleaseItemAsync(_completed);
            ct.ThrowIfCancellationRequested();
            _completed = false;
            long opening = Environment.TickCount64;
            _app.Log.Write(DiagnosticEvent.PlaybackOpening);
            var (session, start) = await OpenEntryAsync(entry, ct);
            ct.ThrowIfCancellationRequested();
            _loadId = State.LoadId;
            _loading = false;
            _error = false;
            if (_pendingEnd?.LoadId == _loadId)
            {
                HandleEnd(_pendingEnd);
                return;
            }
            _pendingEnd = null;
            _app.Log.Write(DiagnosticEvent.PlaybackStarted, _loadId, position: start, duration: State.Duration,
                elapsedMs: Environment.TickCount64 - opening);
            _ui.Status.Visibility = Visibility.Collapsed;
            _audioDelay = _subtitleDelay = 0;
            await Engine.SetAsync("audio-delay", "0");
            await Engine.SetAsync("sub-delay", "0");
            ct.ThrowIfCancellationRequested();
            // A failed open only suspends pinning to show the recovery actions.
            if (Settings.AlwaysOnTop && !_pinned) SetPinned(true, remember: false);
            Tick();
            if (session.InitialTracks is { } initial &&
                (initial.AudioIndex is { } audio && !Selected("audio", audio) ||
                 initial.SubtitleIndex is { } sub && !Selected("sub", sub)))
                Message("所选音频或字幕已不可用，已改用自动选择。");
            _ = LoadCommentsAsync(session, ct);
            _ = LoadAudioAsync(session, ct);
            _ = LoadSubtitlesAsync(session, ct);
            _ = ExtendQueueAsync(session, ct);

            bool Selected(string type, int index) => State.Tracks.Any(t =>
                t.Type == type && t.FfmpegIndex == index && !t.External && t.Selected && !t.Secondary);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var code = _session?.LastHttpError;
            FailCurrent(code != null ? $"服务器未能提供视频流 (HTTP {code})。请检查账号权限或链接是否过期。" : Failure(ex), ex);
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        finally { _transition.Release(); }
    }

    private void RefreshQueue()
    {
        _ui.Previous.IsEnabled = _index > 0;
        _ui.Next.IsEnabled = _index + 1 < _items.Count;
        RefreshTaskbar();
        if (_panel == "queue") { ClosePanel(); PanelFor("queue"); }
    }

    private async Task ExtendQueueAsync(MediaSession session, CancellationToken ct)
    {
        if (session.Item is not { Source: { Kind: SourceKind.Emby } server, Media: { IsEpisode: true } episode }) return;
        var client = _app.ClientFor(server);
        bool Unchanged(int count) => !ct.IsCancellationRequested && ReferenceEquals(_session, session) && _items.Count == count;
        try
        {
            // Keep startup independent from the episode catalogue. Only fetch the next season near the tail.
            if (_items.Count == 1)
            {
                var season = await EpisodeQueue.SeasonAsync(client, Entry, ct);
                if (!Unchanged(1) || season == null) return;
                _items.Clear();
                _items.AddRange(season.Value.Items);
                _index = season.Value.Index;
                RefreshQueue();
            }
            int count = _items.Count;
            if (count - _index > 2 || _items[^1].Source != server || _items[^1].Media is not { } tail ||
                tail.SeriesId != episode.SeriesId || tail.SeasonId != episode.SeasonId) return;
            var next = await EpisodeQueue.NextAsync(client, tail, ct);
            if (!Unchanged(count) || next.Count == 0) return;
            var ids = _items.Select(i => i.Key).ToHashSet(StringComparer.Ordinal);
            _items.AddRange(next.Where(i => ids.Add(i.Key)));
            RefreshQueue();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (ReferenceEquals(_session, session) && !ct.IsCancellationRequested)
                Message("暂时无法加载后续剧集，当前播放不受影响。");
        }
    }

    private Task LoadMediaAsync(MediaSession session, double start, CancellationToken ct) =>
        Engine.LoadAsync(session.Address, start, session.InitialTracks, ct);

    private async Task LoadAudioAsync(MediaSession session, CancellationToken ct)
    {
        if (session.Ticket?.Audio is not { } audio) return;
        try
        {
            string address = session.RegisterAudio(audio);
            await Engine.CommandAsync("audio-add", address, "auto", audio.Label, audio.Language);
            ct.ThrowIfCancellationRequested();
            if (await FindExternalAsync(address, "audio", ct) is not { } id) throw new InvalidDataException();
            ct.ThrowIfCancellationRequested();
            session.LinkAudio(id, audio.Index);
            if (!session.AudioChosen) await Engine.SetAsync("aid", id.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (Exception)
        {
            Message("无法载入所选外挂音频。");
            if (!session.AudioChosen && State.Tracks.FirstOrDefault(t => t is { Type: "audio", External: false }) is { } fallback)
                Run(() => Engine.SetAsync("aid", fallback.Id.ToString(CultureInfo.InvariantCulture)));
        }
    }

    private async Task LoadSubtitlesAsync(MediaSession session, CancellationToken ct)
    {
        if (session.Subtitles.Count == 0) return;
        int? requested = session.Item.Streams.SubtitleIndex;
        var languages = Settings.SubtitleLanguages.Split([',', ';', '，', ' '],
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        int Rank(string language)
        {
            int rank = Array.FindIndex(languages, lang => string.Equals(lang, language, StringComparison.OrdinalIgnoreCase));
            return rank >= 0 ? rank : int.MaxValue;
        }
        bool chosen = false;
        foreach (var track in session.Subtitles.OrderByDescending(t => requested >= 0 && t.Index == requested)
                     .ThenBy(t => Rank(t.Language)).ThenByDescending(t => t.Default))
        {
            if (ct.IsCancellationRequested) return;
            try
            {
                var address = await session.ResolveSubtitleAsync(track, ct);
                ct.ThrowIfCancellationRequested();
                if (Path.IsPathFullyQualified(address) && await FindExternalAsync(address, "sub", ct) != null) continue;
                ct.ThrowIfCancellationRequested();
                await Engine.CommandAsync("sub-add", address, "auto", track.Title, track.Language);
                ct.ThrowIfCancellationRequested();
                if (await FindExternalAsync(address, "sub", ct) is not { } stream) continue;
                ct.ThrowIfCancellationRequested();
                if (track.Index is { } serverIndex) session.LinkSubtitle(stream, serverIndex);
                // A late sidecar must never replace either a preselected embedded
                // track or a newer manual choice made in the playback drawer.
                if (chosen || _subChosen) continue;
                var current = State.Tracks.FirstOrDefault(t => t is { Type: "sub", Selected: true, Secondary: false });
                if (requested >= 0 ? track.Index == requested : current == null ||
                    Rank(track.Language) < Rank(current.Language) || track.Default && Rank(track.Language) == Rank(current.Language))
                {
                    await Engine.SetAsync("sid", stream.ToString(CultureInfo.InvariantCulture));
                    chosen = true;
                }
            }
            catch (Exception ex) { if (!ct.IsCancellationRequested) Message("有外挂字幕无法读取  " + Failure(ex)); }
        }
        if (!ct.IsCancellationRequested && !chosen && !_subChosen && session.Item.Streams.TranslateSubtitle &&
            session.Subtitles.Any(s => s.Index == requested))
        {
            _subChosen = true;
            Message("未能载入所选原字幕，未开始翻译。");
        }
    }

    private async Task<int?> FindExternalAsync(string address, string type, CancellationToken ct)
    {
        if (!int.TryParse(await Engine.GetAsync("track-list/count"), out int count)) return null;
        for (int i = count - 1; i >= 0; i--)
        {
            ct.ThrowIfCancellationRequested();
            string? file = await Engine.GetAsync($"track-list/{i}/external-filename");
            if (!string.Equals(address, file, StringComparison.Ordinal) &&
                !(Path.IsPathFullyQualified(address) && string.Equals(address, file?.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase))) continue;
            if (await Engine.GetAsync($"track-list/{i}/type") == type &&
                int.TryParse(await Engine.GetAsync($"track-list/{i}/id"), out int id)) return id;
        }
        return null;
    }

    private void PlaybackEnded(PlaybackEnd end)
    {
        Dispatcher.InvokeAsync(() => HandleEnd(end));
    }

    // ShowDialog runs a nested dispatcher. Unwind it before closing the video window,
    // including when playback reaches EOF while a native file picker is still open.
    private T? Prompt<T>(Func<T> show)
    {
        if (_prompt != null || _closing) return default;
        var prompt = _prompt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var value = show();
            return _closeAfterPrompt ? default : value;
        }
        finally
        {
            _prompt = null;
            if (_closeAfterPrompt)
            {
                _closeAfterPrompt = false;
                prompt.TrySetCanceled();
                Dispatcher.BeginInvoke(DispatcherPriority.Background, Close);
            }
            else
            {
                prompt.TrySetResult();
                // Give the picker result a chance to start its asynchronous file check first.
                if (_pendingEnd != null) Dispatcher.BeginInvoke(DispatcherPriority.Background, ResumePendingEnd);
            }
        }
    }

    private void ResumePendingEnd()
    {
        if (_loading || _closing || _prompt != null || _openingMedia != 0 || _pendingEnd is not { } end) return;
        _pendingEnd = null;
        if (end.LoadId == _loadId) HandleEnd(end);
    }

    private void HandleEnd(PlaybackEnd end)
    {
        if (_closing || _error) return;
        // A very short file can end while the FILE_LOADED continuation is still queued.
        if (_loading) { _pendingEnd = end; return; }
        if (end.LoadId != _loadId || _session == null) return;
        _session.ObserveEnd(State);
        if (_prompt != null || _openingMedia != 0)
        {
            // A new file may be selected instead of returning to the library.
            // Record how this item ended even if its delayed end event is superseded.
            if (end.IsError || _session.EndedEarly) _session.MarkInterrupted();
            else _completed = true;
            _pendingEnd = end;
            return;
        }
        _pendingEnd = null;
        if (_session.PreloadRejected && (end.IsError || _session.EndedEarly || !State.Started))
        {
            // A signed URL can expire after FILE_LOADED while the decoder is
            // still reading the local prefix. A fresh, unprefetched session can
            // never take this branch again.
            _session.MarkInterrupted();
            _retryAt = _session.RecoveryPosition > 0 ? _session.RecoveryPosition : _session.ResumeAt;
            Change(_index, retry: true);
            return;
        }
        if (end.IsError) FailCurrent(end.Error ?? "视频播放中断。");
        else if (_session.EndedEarly)
            FailCurrent("连接提前中断，已保留播放位置。请检查网络后重试。");
        else Finish();
    }

    private void FailCurrent(string reason, Exception? error = null)
    {
        _app.Log.Write(DiagnosticEvent.PlaybackError, State.LoadId, position: State.Position,
            status: _session?.LastHttpError, code: (error as MpvException)?.ErrorCode, error: error);
        _videoGlass?.Sync(null);
        if (_pinned) SetPinned(false, remember: false);
        _loading = false;
        _error = true;
        _loadId = 0;
        _pendingSeek = null;
        _ui.Timeline.IsEnabled = false;
        _ui.Timeline.CancelGesture();
        ResetTelemetry();
        ResetSpeech();
        EndPreload();
        _itemLife?.Cancel();
        _ui.Danmaku.Clear();
        _ui.Skip.Visibility = Visibility.Collapsed;
        _cue = null;
        ClosePanel();
        Status(reason, true);
        if (_session is not { } failed) return;
        failed.MarkInterrupted();
        if (failed.RecoveryPosition > 0) _retryAt = failed.RecoveryPosition;
        _ = ReleaseFailedAsync(failed);
    }

    private async Task ReleaseFailedAsync(MediaSession failed)
    {
        await _transition.WaitAsync();
        try
        {
            if (ReferenceEquals(_session, failed)) await ReleaseItemAsync(false);
        }
        catch (Exception ex) { Trace.WriteLine(ex.GetType().Name); }
        finally { _transition.Release(); }
    }

    private void Finish()
    {
        if (_closing || _loading) return;
        if (Settings.AutoNext && _index + 1 < _items.Count) Change(_index + 1, true);
        else { _completed = true; Close(); }
    }

    private void SamplePosition()
    {
        // Closing immediately after seeking may precede the next 120 ms UI update.
        // Only trust the decoded clock for this load, never an unconfirmed pointer target.
        var state = State;
        if (_loading || _error || _completed || _pendingEnd != null || !state.Loaded || state.LoadId != _loadId ||
            state.Seeking || _pendingSeek?.Settled(state, Now) == false) return;
        _session?.SamplePosition(state);
    }

    private async Task ReleaseItemAsync(bool finished)
    {
        if (_session is not { } previous) return;
        _app.Log.Write(DiagnosticEvent.PlaybackStopped, State.LoadId, position: State.Position, duration: State.Duration);
        _decodedTracks.Clear();
        _lastSubtitle = default;
        _session = null;
        // Queue the native stop before a profile write, network request or relay shutdown.
        var stop = _mpv?.StopAsync() ?? Task.CompletedTask;
        var (relay, report) = previous.Close(finished);
        // ProgressReporter limits the lifetime of each final report to five seconds.
        // Track only outstanding work for this window. A slow /Stopped must not gate decode.
        TrackCleanup(report);
        await Task.WhenAll(stop, relay);
    }

    private void TrackCleanup(Task cleanup)
    {
        _finalTasks.RemoveAll(static task => task.IsCompleted);
        if (!cleanup.IsCompletedSuccessfully) _finalTasks.Add(ObserveCleanupAsync(cleanup));
    }

    private static async Task ObserveCleanupAsync(Task cleanup)
    {
        try { await cleanup; }
        catch (Exception error) { Trace.WriteLine(error.GetType().Name); }
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closed) return;
        e.Cancel = true;
        if (_closing) return;
        if (_prompt != null)
        {
            _closeAfterPrompt = true;
            Sheet.DismissOwned(_ui);
            return;
        }
        _closing = true;
        _videoGlass?.Dispose();
        _hudFinish.Stop();
        SamplePosition();
        _pendingSeek = null;
        _ui.Timeline.CancelGesture();
        _ui.Volume.CancelGesture();
        _timer.Stop();
        CancelSurfacePress();
        _displayTimer.Stop();
        EndPreload();
        _itemLife?.Cancel();
        _ui.Danmaku.Clear();
        // Leave the native HWND alive until mpv is detached. Hide only after returning
        // from WPF's Closing callback, which forbids changing window visibility.
        await Dispatcher.Yield(DispatcherPriority.Send);
        if (Leaving != null)
        {
            _ui.Hide();
            Hide();
            Leaving.Invoke();
        }
        await _transition.WaitAsync();
        try
        {
            if (_mpv != null) _mpv.Ended -= PlaybackEnded;
            await ReleaseItemAsync(_completed);
        }
        catch (Exception ex) { Trace.WriteLine(ex.GetType().Name); }
        finally
        {
            try { if (_mpv != null) await _mpv.DisposeAsync(); }
            catch (Exception error) { Trace.WriteLine(error.GetType().Name); }
            await Task.WhenAll(_finalTasks);
            _finalTasks.Clear();
            _itemLife?.Dispose();
            _app.Save();
            _closed = true;
            _ui.Close();
            _transition.Release();
            Close();
        }
    }

    private void Status(string text, bool error = false)
    {
        _ui.StatusText.Text = text;
        _ui.Status.Visibility = Visibility.Visible;
        _ui.Spinner.Visibility = error ? Visibility.Collapsed : Visibility.Visible;
        _ui.ErrorButtons.Visibility = error ? Visibility.Visible : Visibility.Collapsed;
        _error = error;
        RefreshTaskbar();
        if (error) Reveal();
    }

    private void RefreshTaskbar()
    {
        var state = State;
        _taskbar.Update(state.Position, state.Duration, state.Paused,
            _closing || _loading || !state.Loaded || (state.Buffering && _session?.IsRemote == true), _error,
            !_closing && _mpv != null && _index > 0, !_closing && _mpv != null && _index + 1 < _items.Count);
    }

    private void Message(string text)
    {
        _messageUntil = Now + 2.6;
        _ui.MessageLabel.Text = text;
        _ui.Message.Visibility = Visibility.Visible;
    }

    private void RefreshTransport()
    {
        if (_loading || _error || _closing || _session == null || _dragging) return;
        var state = State;
        if (!state.Loaded || state.LoadId != _loadId) return;
        // Update the playhead before a newly visible or resized rail is drawn.
        bool wasUpdating = _updating;
        _updating = true;
        try
        {
            ShowPosition(_pendingSeek?.Target ?? state.Position);
            UpdateTelemetry(state, _session);
        }
        finally { _updating = wasUpdating; }
    }

    private void RebuildTimeline(PlaybackSnapshot state, bool rulesChanged = false)
    {
        if (_session == null || !state.Loaded || state.LoadId != _loadId) return;
        var updated = _session.Skips(state);
        updated.PreserveDecisions(_skips, rulesChanged);
        _skips = updated;
        _chapters = _session.Chapters(state);
        DrawMarks();
        if (_panel == "chapter" && !rulesChanged) RefreshChapterList(state);
    }

    private void Tick()
    {
        if (_closing || _mpv == null) return;
        if (Now >= _messageUntil && _ui.Message.Visibility == Visibility.Visible) _ui.Message.Visibility = Visibility.Collapsed;
        if (_error || _session == null) return;
        if (_loading)
        {
            if (_networkRate != null) UpdateNetworkSpeed(_session, default);
            return;
        }
        _session.UpdateDiskClock(_mpv.Snapshot);
        var state = State;
        _videoGlass?.Sync(state.LoadId == _loadId ? state : null, WindowState != WindowState.Minimized);
        if (!state.Loaded || state.LoadId != _loadId) return;
        if (_speechSession != null) SyncSpeech(state);
        if (_pinned) FitPinnedVideo(state);
        if (_networkRate != null) UpdateNetworkSpeed(_session, state.Cache);
        if (_dragging && Now >= _holdAt) HoldForScrub(state);
        UpdateHudVisibility();
        if (state.Buffering && _session.IsRemote) ShowBuffering(state);
        else
        {
            _ui.Status.Visibility = Visibility.Collapsed;
            RefreshTaskbar();
        }
        _ui.Toggle.Content = state.Paused ? Glyph.PlaySolid : Glyph.Pause;
        _ui.Sound.Content = state.Muted || state.Volume < .5 ? Glyph.Mute : Glyph.Volume;
        if (_shownSpeed != state.Speed)
        {
            _shownSpeed = state.Speed;
            _ui.Rate.Content = $"{_shownSpeed:0.##}×";
        }
        if (_pendingSeek?.Settled(state, Now) == true) _pendingSeek = null;
        _ui.Danmaku.Sync(_pendingSeek?.Target ?? state.Position,
            state.Paused || state.Buffering || state.Seeking || _pendingSeek != null, state.Speed);
        bool chaptersChanged = !ReferenceEquals(_lastChapters, state.Chapters) && !_lastChapters.SequenceEqual(state.Chapters);
        _lastChapters = state.Chapters;
        // Selecting an edition reloads the title within the same mpv load. A rejected
        // selection or clicking the current title must leave viewing decisions intact.
        int? edition = state.Editions.Count > 1 ? state.Editions.FirstOrDefault(e => e.Selected)?.Id : null;
        if (_editionId != edition)
        {
            CancelTranslation();
            _editionId = edition;
            _skips = null;
            _cue = null;
            _pendingSeek = null;
        }
        UpdateSubtitleTracks(state);
        if (_pendingSeek == null && !_dragging)
            _session.PrepareTracks(state, _editionId == null ? TranslationSource(state) : null);
        _updating = true;
        if (Math.Abs(_duration - state.Duration) > .25 || _skips == null || chaptersChanged)
        {
            _duration = state.Duration;
            _ui.Timeline.Maximum = Math.Max(1, state.Duration);
            RebuildTimeline(state);
        }
        if (Math.Abs(state.Volume - Settings.Volume) < .5) _volumeUntil = 0;
        if (!_ui.Volume.IsScrubbing) _ui.Volume.Value = Math.Clamp(_volumeUntil > Now ? Settings.Volume : state.Volume, 0, 100);
        _ui.Timeline.IsEnabled = state.Seekable && _duration > 0;
        if (!_dragging && _ui.Bottom.Visibility == Visibility.Visible) ShowPosition(_pendingSeek?.Target ?? state.Position);
        UpdateTelemetry(state, _session);
        _updating = false;
        if (_pendingSeek == null && !_dragging) _session.Tick(state, Now);
        UpdatePreload(state);
        if (_session.SyncWarning && !_warning) { _warning = true; Message("进度同步失败，请检查服务器连接。"); }
        if (_hdrHint != null) _hdrHint.Text = state.Diagnostics.HdrStatus;
        if (_panel == "info" && Now > _nextDiagnostics)
        {
            _nextDiagnostics = Now + (state.Buffering ? .25 : 1);
            UpdateDiagnostics();
        }
        UpdateSkipPrompt(state);
    }

    private void ShowPosition(double seconds)
    {
        _ui.Timeline.Value = Math.Clamp(seconds, 0, _ui.Timeline.Maximum);
        ShowClock(seconds);
    }

    private void ShowClock(double seconds)
    {
        // mpv publishes several samples per displayed second. Avoid rebuilding and
        // reshaping both timestamps at the playback tick rate, also while scrubbing.
        var label = (Math.Truncate(seconds), _duration > 0 ? Math.Truncate(_duration) : -1);
        if (_timeLabel == label) return;
        _timeLabel = label;
        _ui.Position.Text = $"{Format.Time(seconds)}  /  {(_duration > 0 ? Format.Time(_duration) : "直播")}";
    }
}
