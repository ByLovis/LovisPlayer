using System.Windows.Controls.Primitives;
using LovisPlayer.Playback;

namespace LovisPlayer.Desktop;

internal sealed partial class PlayerWindow
{
    private double _audioDelay, _subtitleDelay;
    private bool _heldForScrub;
    private double _holdAt;
    private double _hoverX;
    private (long Second, string? Chapter)? _hoverLabel;
    private string? _previewKey;
    private CancellationTokenSource? _preview;
    private static readonly double[] Speeds = [.25, .5, .75, 1, 1.1, 1.25, 1.5, 1.75, 2, 2.5, 3, 4];

    private async void Run(Func<Task> command)
    {
        if (_closing || _mpv == null) return;
        try { await command(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_closing) Message(Failure(ex)); }
    }

    private void WireControls()
    {
        var ui = _ui;
        ui.GoBack.Click += (_, _) => Close();
        ui.Exit.Click += (_, _) => Close();
        ui.CancelPlayback.Click += (_, _) => Close();
        ui.Retry.Click += (_, _) => Change(_index, retry: true);
        ui.Next.Click += (_, _) => Change(_index + 1);
        ui.Previous.Click += (_, _) => Change(_index - 1);
        ui.Toggle.Click += (_, _) => TogglePause();
        ui.Sound.Click += (_, _) => ToggleMute();
        ui.Volume.ValueChanged += (_, _) => { if (!_updating && _mpv != null) SetVolume(ui.Volume.Value); };
        ui.Rate.Click += (_, _) => PanelFor("speed");
        ui.Stats.Click += (_, _) => PanelFor("info");
        ui.Chapters.Click += (_, _) => PanelFor("chapter");
        ui.Queue.Click += (_, _) => PanelFor("queue");
        ui.Subtitle.Click += (_, _) => PanelFor("sub");
        ui.Audio.Click += (_, _) => PanelFor("audio");
        ui.Comments.Click += (_, _) => PanelFor("comments");
        ui.OptionsButton.Click += (_, _) => PanelFor("options");
        WirePin();
        WireHudVisibility();
        ui.Full.Click += (_, _) => ToggleFullScreen();
        ui.Minimize.Click += (_, _) => WindowState = WindowState.Minimized;
        ui.Maximize.Click += (_, _) => Maximize();
        ui.CloseDrawer.Click += (_, _) => ClosePanel();
        ui.AcceptSkip.Click += (_, _) => AcceptSkip();
        ui.DismissSkip.Click += (_, _) => DismissSkip();

        // UI Automation's RangeValue pattern changes the slider without a mouse-up.
        // Keep pointer scrubbing preview-only and never seek in response to a playback tick.
        ui.Timeline.ValueChanged += (_, e) =>
        {
            if (!_updating && !_dragging && !_loading && !_closing && ui.Timeline.IsEnabled)
                Seek(e.NewValue);
        };
        ui.Timeline.Started += () =>
        {
            // Keep clicks responsive. Pause only when holding the rail, or immediately
            // near EOF so the current movie cannot advance while choosing an earlier frame.
            _holdAt = Now + .12;
            if (_duration - State.Position <= Math.Max(2, State.Speed)) HoldForScrub(State);
        };
        ui.Timeline.Committed += seconds => Seek(seconds);
        ui.Timeline.Released += () =>
        {
            if (!_heldForScrub) return;
            _heldForScrub = false;
            if (!_loading && !_error && !_closing) Run(() => Engine.SetAsync("pause", "no"));
        };
        ui.Timeline.Pointed += PreviewAt;
        ui.Timeline.IsVisibleChanged += (_, _) => { if (!ui.Timeline.IsVisible) HidePreview(); };
        ui.Timeline.LeftTrack += HidePreview;
        ui.HoverBox.SizeChanged += (_, _) => PositionPreview();
        ui.Timeline.SizeChanged += (_, _) => PositionPreview();
        ui.Skip.SizeChanged += (_, _) => PositionPreview();
        ui.Skip.IsVisibleChanged += (_, _) => PositionPreview();
        WireSurface();
        ui.PreviewMouseWheel += (_, e) =>
        {
            if (ui.Drawer.IsMouseOver) return;
            SetVolume(Settings.Volume + (e.Delta > 0 ? 4 : -4));
            Reveal();
            e.Handled = true;
        };
        ui.PreviewKeyDown += HandleKey;
        PreviewKeyDown += HandleKey;
        ui.DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.UnicodeText)
                ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        };
        ui.Drop += (_, e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) OpenAdditional(paths);
            else if (e.Data.GetData(DataFormats.UnicodeText) is string text && FileLibrary.IsStream(text.Trim()))
                OpenAdditional([text]);
        };
    }

    internal bool IsClosing => _closing;
    internal bool HasRegularMedia => _items.Any(i => !i.IsTest);

    private void OpenFiles(bool append)
    {
        if (Prompt(() => MediaPicker.Files(_ui)) is { } files) OpenAdditional(files, append);
    }

    private void OpenStream(bool append)
    {
        if (Prompt(() => MediaPicker.Stream(_ui, _app.Settings.KeepHistory, append)) is { } link)
            OpenAdditional([link.Address], append, link.Remember);
    }

    internal void OpenAdditional(IEnumerable<string> paths, bool append = false, bool rememberStream = false)
    {
        Run(async () =>
        {
            _openingMedia++;
            try { await ImportAsync(paths, append, rememberStream); }
            finally
            {
                _openingMedia--;
                ResumePendingEnd();
            }
        });
    }

    private async Task ImportAsync(IEnumerable<string> paths, bool append, bool rememberStream)
    {
        // A failed item's cancellation token is already signalled. Allow a fresh open
        // from the error screen while still rejecting a late result after a switch.
        var original = _itemLife;
        var lifetime = _error ? CancellationToken.None : original?.Token ?? CancellationToken.None;
        var request = await OpenRequest.ParseAsync(paths, lifetime, rememberStream);
        while (_prompt is { } prompt) await prompt.Task.WaitAsync(lifetime);
        lifetime.ThrowIfCancellationRequested();
        if (_closing || !ReferenceEquals(original, _itemLife)) return;
        if (request.Folder != null || request.Playlist != null)
        {
            Message("请返回媒体库添加文件夹或播放列表。");
            return;
        }
        if (request.Items.Count == 0)
        {
            foreach (var file in request.Subtitles) AddSubtitle(file);
            return;
        }
        int first = _items.Count;
        _items.AddRange(request.Items);
        if (!append) Change(first);
        else
        {
            RefreshQueue();
            Message($"已添加 {request.Items.Count} 项到队列");
        }
    }

    private void HandleKey(object sender, KeyEventArgs e)
    {
        if (e.Handled || _closing || Sheet.OwnsInput(_ui, e) || _prompt != null) return;
        Key key = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        if (e.OriginalSource is TextBoxBase or ComboBox && key != Key.Escape) return;
        if (Keyboard.FocusedElement is ComboBox { IsDropDownOpen: true }) return;
        if (key == Key.Tab)
        {
            _hudIdle.KeyboardNavigation = true;
            Reveal();
            return;
        }
        // Tab navigation gives the focused control first use of its native keys.
        // Pointer clicks return focus to the surface, preserving playback shortcuts.
        if (e.OriginalSource is ButtonBase && key is Key.Space or Key.Enter) return;
        if (e.OriginalSource is Slider && Keyboard.Modifiers == ModifierKeys.None &&
            key is Key.Left or Key.Right or Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End) return;
        if (e.IsRepeat && key is not (Key.Left or Key.Right or Key.Up or Key.Down)) return;
        switch (key)
        {
            case Key.O when Keyboard.Modifiers == ModifierKeys.Control: OpenFiles(false); break;
            case Key.L or Key.U when Keyboard.Modifiers == ModifierKeys.Control: OpenStream(false); break;
            case Key.Escape:
                if (_pinned) SetPinned(false);
                else if (_panel != null) ClosePanel();
                else if (_fullscreen) ToggleFullScreen();
                else Close();
                break;
            case Key.Space or Key.MediaPlayPause: TogglePause(); break;
            case Key.F or Key.F11: ToggleFullScreen(); break;
            case Key.M: ToggleMute(); break;
            case Key.Left: Seek((_pendingSeek?.Target ?? State.Position) - Settings.SeekSeconds); break;
            case Key.Right: Seek((_pendingSeek?.Target ?? State.Position) + Settings.SeekSeconds); break;
            case Key.Up or Key.Down when NudgeSubtitle(key, Keyboard.Modifiers): break;
            case Key.Up: SetVolume(Settings.Volume + 4); break;
            case Key.Down: SetVolume(Settings.Volume - 4); break;
            case Key.Back: SetSpeed(1); break;
            case Key.Home: Seek(0); break;
            case Key.PageUp or Key.MediaPreviousTrack: Change(_index - 1); break;
            case Key.PageDown or Key.MediaNextTrack: Change(_index + 1); break;
            case Key.OemOpenBrackets: SetSpeed(Speeds.LastOrDefault(s => s < State.Speed - .01, .25)); break;
            case Key.OemCloseBrackets: SetSpeed(Speeds.FirstOrDefault(s => s > State.Speed + .01, 4)); break;
            case Key.I: PanelFor("info"); break;
            case Key.C: PanelFor("chapter"); break;
            case Key.Q: PanelFor("queue"); break;
            case Key.S: ToggleSubtitles(); break;
            case Key.D: ToggleComments(); break;
            case Key.Enter when _cue != null && _ui.Skip.IsVisible && _panel == null:
                if (_ui.DismissSkip.IsKeyboardFocusWithin) DismissSkip();
                else AcceptSkip();
                break;
            default: return;
        }
        CancelSurfacePress();
        Reveal();
        e.Handled = true;
    }

    private void Maximize()
    {
        if (_fullscreen) ToggleFullScreen();
        else WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void HoldForScrub(PlaybackSnapshot state)
    {
        if (_heldForScrub || state.Paused || !state.Loaded || _loading || _error || _closing) return;
        _heldForScrub = true;
        Run(() => Engine.SetAsync("pause", "yes"));
    }

    private void TogglePause()
    {
        if (_loading || _error || !State.Loaded) return;
        if (_heldForScrub) { _heldForScrub = false; return; }
        Run(() => Engine.CommandAsync("cycle", "pause"));
        Reveal();
    }

    private void SetVolume(double value)
    {
        int volume = Math.Clamp((int)Math.Round(value), 0, 100);
        if (Settings.Volume == volume && !Settings.Mute &&
            (_volumeUntil > Now || (!State.Muted && Math.Abs(State.Volume - volume) < .5))) return;
        bool unmute = Settings.Mute || (State.Muted && _volumeUntil <= Now);
        Settings.Volume = volume;
        _volumeUntil = Now + 1;
        Settings.Mute = false;
        // Queue volume before unmuting. Avoid an older async write racing the last pointer sample.
        Run(() => Engine.SetAsync("volume", Number(volume)));
        if (unmute) Run(() => Engine.SetAsync("mute", "no"));
        Message($"音量  {volume}%");
    }

    private void ToggleMute()
    {
        Settings.Mute = !Settings.Mute;
        Run(() => Engine.SetAsync("mute", Settings.Mute ? "yes" : "no"));
        Message(Settings.Mute ? "已静音" : "已取消静音");
    }

    private void SetSpeed(double speed)
    {
        Settings.Speed = Math.Clamp(speed, .25, 4);
        Run(() => Engine.SetAsync("speed", Number(Settings.Speed)));
        Message($"播放速度  {Settings.Speed:0.##}×");
    }

    private void Seek(double value, bool manual = true)
    {
        if (_duration <= 0 || _loading || _error || _closing || !State.Seekable || !double.IsFinite(value)) return;
        double seconds = Math.Clamp(value, 0, Math.Max(0, _duration - .1));
        if (manual) _skips?.UserSeek(seconds);
        var state = State;
        _session?.TrackSeek(seconds, state.RestartCount, manual);
        var request = _pendingSeek = new PendingSeek(seconds, Now, state.Position, state.RestartCount);
        _app.Log.Write(DiagnosticEvent.PlaybackSeek, state.LoadId, position: seconds);
        _updating = true;
        try { ShowPosition(seconds); }
        finally { _updating = false; }
        // A keyboard or accessibility seek may arrive after the controls have faded out.
        if (manual) Reveal();
        _cue = null;
        _ui.Skip.Visibility = Visibility.Collapsed;
        Run(async () =>
        {
            try { await Engine.CommandAsync("seek", Number(seconds), "absolute+exact"); }
            catch
            {
                if (_pendingSeek != request) return;
                _pendingSeek = null;
                _session?.CancelSeek();
                throw;
            }
        });
        _ui.Danmaku.Sync(seconds, true, State.Speed);
    }

    private void PreviewAt(double x)
    {
        _hoverX = x;
        if (_dragging)
        {
            _ui.Hover.Cancel(PaintPreview);
            Scrub(x);
            return;
        }
        // Coalesce high-frequency hover samples behind user input. A move that
        // invalidates the time label must not starve the next click or wheel.
        _ui.Hover.Request(PaintPreview);
    }

    private void PaintPreview()
    {
        if (_ui.Timeline.IsVisible && !_dragging) Scrub(_hoverX);
    }

    private double PreviewWidth => _ui.Timeline.ActualWidth - (_ui.Drawer.IsVisible ? _ui.Drawer.Width + 12 : 0);

    private double PreviewCeiling => _ui.NetworkBadge.IsVisible
        ? _ui.NetworkBadge.Margin.Top + _ui.NetworkBadge.Height + 6 : 64;

    private double PreviewHeight => _ui.ActualHeight - PreviewCeiling -
        (_ui.Skip.IsVisible ? _ui.Skip.Margin.Bottom + _ui.Skip.ActualHeight + 8 :
            _ui.Bottom.Margin.Bottom + _ui.Bottom.Height + 16);

    internal void Scrub(double x)
    {
        if (_closing || _loading || _duration <= 0 || !_ui.Timeline.IsEnabled) return;
        double seconds = _ui.Timeline.ValueAt(x);
        if (_dragging) ShowClock(seconds);
        double room = PreviewWidth;
        if (room < 84)
        {
            if (_ui.SeekTip.IsVisible) HidePreview();
            return;
        }
        // A short window may fit a clock beside the skip prompt but not a
        // multiline chapter name above it. Never paint over the speed label.
        if (_ui.NetworkBadge.IsVisible && _ui.Skip.IsVisible && PreviewHeight < 40)
            room = Math.Max(84, room - _ui.Skip.ActualWidth - 8);
        double labelWidth = Math.Min(248, room - 24);
        if (_ui.HoverTime.MaxWidth != labelWidth) _ui.HoverTime.MaxWidth = labelWidth;
        var (chapter, image) = _chapters.At(seconds);
        _hoverX = x;
        var label = ((long)seconds, chapter);
        if (label != _hoverLabel)
        {
            _hoverLabel = label;
            _ui.HoverTime.Text = Format.Join(Format.Time(seconds), chapter);
        }
        if (_ui.SeekTip.Visibility != Visibility.Visible) _ui.SeekTip.Visibility = Visibility.Visible;
        UpdatePreview(_ui.ActualHeight < 310 || room < 208 || PreviewHeight < 148 ? null : image);
        PositionPreview();
    }

    private void PositionPreview()
    {
        if (!_ui.SeekTip.IsVisible) return;
        if (_ui.HoverImage.IsVisible && PreviewHeight < _ui.HoverBox.ActualHeight)
        {
            UpdatePreview(null);
            return;
        }
        double hint = Math.Max(60, _ui.HoverBox.ActualWidth);
        double width = PreviewWidth;
        if (width < 84 || (_ui.Drawer.IsVisible && hint > width + 1)) { HidePreview(); return; }
        double left = Math.Clamp(_hoverX - hint / 2, 0, Math.Max(0, width - hint));
        double bottom = 16;
        // The prompt and rail share a right edge. Move only the preview, even if the
        // cue appears while the pointer is stationary or the artwork arrives later.
        double free = width - _ui.Skip.ActualWidth - 8;
        if (_ui.Skip.IsVisible && left + hint > free)
        {
            double above = _ui.Skip.Margin.Bottom + _ui.Skip.ActualHeight + 8;
            if (PreviewHeight < _ui.HoverBox.ActualHeight && free >= hint)
                left = free - hint;
            else
                bottom = above - _ui.Bottom.Margin.Bottom - _ui.Bottom.Height;
        }
        // SetLeft forces a full canvas arrange on every pointer sample. Move just
        // the retained visual and re-arrange only when the skip prompt changes.
        _ui.PreviewShift.X = left;
        if (Canvas.GetBottom(_ui.HoverBox) != bottom) Canvas.SetBottom(_ui.HoverBox, bottom);
    }

    private void HidePreview()
    {
        _ui.Hover.Cancel(PaintPreview);
        _ui.SeekTip.Visibility = Visibility.Collapsed;
        UpdatePreview(null);
    }

    private void UpdatePreview(Artwork? image)
    {
        if (_previewKey == image?.Key) return;
        _previewKey = image?.Key;
        _preview?.Cancel();
        _preview = null;
        _ui.HoverImage.Source = null;
        _ui.HoverImage.Visibility = Visibility.Collapsed;
        if (image == null || _itemLife == null) return;
        _preview = CancellationTokenSource.CreateLinkedTokenSource(_itemLife.Token);
        _ = ShowPreviewAsync(image, _preview);
    }

    private async Task ShowPreviewAsync(Artwork image, CancellationTokenSource request)
    {
        try
        {
            // Crossing a dozen chapters during one mouse movement must not start a dozen transfers.
            await Task.Delay(155, request.Token);
            var bitmap = await _app.Art.GetAsync(image, request.Token);
            if (bitmap == null || request.IsCancellationRequested || !ReferenceEquals(request, _preview)) return;
            _ui.HoverImage.Source = bitmap;
            _ui.HoverImage.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(request, _preview)) _preview = null;
            request.Dispose();
        }
    }

    private void DrawMarks()
    {
        var skips = Settings.Skip == SkipMode.Off ? null : _skips;
        _ui.Marks.Update(_chapters.Chapters, _duration, skips?.Intro, skips?.Credits);
    }

    private Task ApplyPairPositionAsync(int value) =>
        Engine.SetAsync("file-local-options/secondary-sub-pos", Number(value));

    private void SetSubtitlePosition(bool secondary, int requested)
    {
        if (BilingualMode)
        {
            int value = Math.Clamp(requested, 40, 100);
            if (value == _pairPosition) return;
            _pairPosition = value;
            if (TranslationActive) Run(() => ApplyPairPositionAsync(value));
            if (_primaryPlacement != null) _primaryPlacement.Value = value;
            return;
        }
        int position = Math.Clamp(requested, 0, 100);
        int current = secondary ? Settings.SecondarySubtitlePosition : Settings.SubtitlePosition;
        if (position != current)
        {
            if (secondary) Settings.SecondarySubtitlePosition = position;
            else Settings.SubtitlePosition = position;
            Run(() => Engine.SetAsync(secondary ? "secondary-sub-pos" : "sub-pos", Number(position)));
        }
        var slider = secondary ? _secondaryPlacement : _primaryPlacement;
        if (slider != null && slider.Value != position) slider.Value = position;
    }

    internal bool NudgeSubtitle(Key key, ModifierKeys modifiers)
    {
        bool secondary = modifiers == (ModifierKeys.Control | ModifierKeys.Shift);
        if (key is not (Key.Up or Key.Down) || (!secondary && modifiers != ModifierKeys.Control)) return false;
        if (BilingualMode)
        {
            SetSubtitlePosition(false, _pairPosition + (key == Key.Up ? -1 : 1));
            Message($"双语字幕位置  {_pairPosition}%");
            return true;
        }
        int current = secondary ? Settings.SecondarySubtitlePosition : Settings.SubtitlePosition;
        SetSubtitlePosition(secondary, current + (key == Key.Up ? -1 : 1));
        Message(secondary ? $"第二字幕位置  {Settings.SecondarySubtitlePosition}%" : $"主字幕位置  {Settings.SubtitlePosition}%");
        return true;
    }

    private bool SubtitlesEnabled => _session?.SubtitlesEnabled ?? Settings.Subtitles;

    private void ToggleSubtitles()
    {
        Run(() => ShowSubtitlesAsync(!SubtitlesEnabled));
        Message(SubtitlesEnabled ? "显示字幕" : "隐藏字幕");
    }

    private Task ShowSubtitlesAsync(bool enabled)
    {
        if (_session != null) _session.SubtitlesEnabled = enabled;
        else Settings.Subtitles = enabled;
        if (_subtitleToggle != null) _subtitleToggle.IsChecked = enabled;
        string visibility = enabled ? "yes" : "no";
        string prefix = _session?.LocalSubtitleVisibility == true ? "file-local-options/" : "";
        if (TranslationActive) return Engine.SetAsync(prefix + "secondary-sub-visibility", visibility);
        return Task.WhenAll(Engine.SetAsync(prefix + "sub-visibility", visibility),
            Engine.SetAsync(prefix + "secondary-sub-visibility", visibility));
    }
}
