using System.Diagnostics;
using System.Globalization;
using System.Windows.Threading;
using LovisPlayer.Core;
using LovisPlayer.Playback;

namespace LovisPlayer.Desktop.Controls;

/// <summary>
/// A retained visual for each live comment. Sync on the UI thread with the media
/// position (including immediately after seeks), pausing the clock while buffering.
/// </summary>
public sealed class DanmakuLayer : FrameworkElement
{
    private static readonly Typeface Face = new(
        new FontFamily("Microsoft YaHei UI, Segoe UI Emoji, Segoe UI Symbol, Segoe UI"),
        FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("zh-CN");
    private const double MarginTop = 6;
    private readonly record struct Layout(double Width, int Rows, double Duration, string BlockedWords);
    private readonly VisualCollection _children;
    private readonly Dictionary<int, CommentVisual> _visible = new(DanmakuScheduler.MaxVisible);
    private readonly Dictionary<DanmakuComment, FormattedText> _measured = new();
    private readonly Dictionary<string, double> _naturalWidths = new(StringComparer.Ordinal);
    private readonly DanmakuClock _clock = new();
    private IReadOnlyList<DanmakuComment> _comments = [];
    private DanmakuOptions _options = new();
    private DanmakuScheduler? _scheduler, _preview;
    private readonly Dictionary<int, CommentVisual> _prepared = [];
    private DispatcherOperation? _warmup;
    private long _lastWarm, _entries;
    private nint _outputWindow;
    private Task<DanmakuComposition?>? _starting;
    private DanmakuComposition? _native;
    private bool _attempted;
    private Layout _layout;
    private DanmakuCutouts _cutouts = new(Rect.Empty, Rect.Empty, 0);
    private double _size, _rowHeight, _pixelsPerDip, _alpha, _delay, _offsetY;
    private long _frame;
    private bool _subscribed;
    private readonly DispatcherTimer _nativeTick = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(15)
    };

    // Set by the player to read its immutable, already-published state. No native calls.
    internal Func<PlaybackSnapshot?>? ReadSnapshot { get; set; }

    public DanmakuLayer()
    {
        _children = new VisualCollection(this);
        _nativeTick.Tick += (_, _) =>
        {
            if (!_nativeTick.IsEnabled) return;
            long stamp = Stopwatch.GetTimestamp();
            Sample(Stopwatch.GetElapsedTime(0, stamp), stamp);
        };
        ClipToBounds = true;
        UseLayoutRounding = false;
        SnapsToDevicePixels = false;
        IsHitTestVisible = false;
        Focusable = false;
        Loaded += (_, _) => Rebuild();
        Unloaded += (_, _) => Release();
        IsVisibleChanged += (_, _) => Rebuild();
    }

    public int Count => _comments.Count;

    internal nint CompositionWindow
    {
        get => _outputWindow;
        set
        {
            VerifyAccess();
            if (_outputWindow == value) return;
            CloseComposition();
            _outputWindow = value;
            Refresh();
        }
    }

    internal bool Independent => _native is { Count: > 0 };
    internal int DisplayedCount => Independent ? _native!.Count : _children.Count;
    internal long Entries => _entries;
    internal long PreparedEntries => _native?.PreparedEntries ?? 0;
    internal double CommittedLeft(int index, long stamp) => Independent
        ? _native!.CommittedLeft(index, stamp)
        : _visible.TryGetValue(index, out var visual) ? visual.Offset.X : double.NaN;

    /// <summary>HUD cutouts move independently of the comment lanes and clock.</summary>
    internal void SetExclusions(Rect drawer, Rect speedBadge, double speedRadius, double drawerRadius = Corners.Panel)
    {
        VerifyAccess();
        var next = new DanmakuCutouts(drawer, speedBadge, speedBadge.IsEmpty ? 0 : speedRadius, drawerRadius);
        if (_cutouts == next) return;
        _cutouts = next;
        UpdateClip();
        if (Independent) Refresh(false);
    }

    private void UpdateClip() => Clip = _cutouts.Clip(RenderSize);

    /// <summary>Positive offsets display all comments later, in media seconds.</summary>
    public double DelaySeconds
    {
        get => _delay;
        set
        {
            VerifyAccess();
            _delay = double.IsFinite(value) ? value : 0;
            Refresh();
        }
    }

    public void SetComments(IReadOnlyList<DanmakuComment> comments)
    {
        VerifyAccess();
        Release(); // Sprite indices are valid only within this comment list.
        _comments = comments;
        Rebuild();
    }

    public void ApplyOptions(DanmakuOptions options)
    {
        VerifyAccess();
        _options = options;
        Rebuild();
    }

    public void Clear()
    {
        VerifyAccess();
        _comments = [];
        _delay = 0;
        _clock.Reset();
        Release();
    }

    public void Sync(double seconds, bool paused, double speed = 1)
    {
        VerifyAccess();
        if (_clock.Observe(seconds, paused, speed, Stopwatch.GetTimestamp(), _subscribed)) Refresh();
    }

    protected override int VisualChildrenCount => _children.Count;
    protected override Visual GetVisualChild(int index) => _children[index];

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        UpdateClip();
        Rebuild();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Rebuild();
    }

    private void Release(bool keepDevice = false)
    {
        SetSubscription(false);
        ResetPreparation();
        if (!keepDevice) CloseComposition();
        _scheduler = _preview = null;
        _visible.Clear();
        _children.Clear();
        _measured.Clear();
        _naturalWidths.Clear();
    }

    private void Rebuild()
    {
        double size = Finite(_options.Size, 24, 12, 72);
        double alpha = Finite(_options.Opacity, 0.88, 0, 1);
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (_size != size || _pixelsPerDip != dpi) Release(keepDevice: true);
        _size = size;
        _pixelsPerDip = dpi;
        _rowHeight = Math.Ceiling(_size * 1.45) + 4;
        double available = Math.Max(0, ActualHeight - 2 * MarginTop);
        double allowed = Math.Min(available, Math.Max(_rowHeight, ActualHeight * Finite(_options.Area, 0.55, 0.1, 0.85)));
        int rows = Math.Min((int)(allowed / _rowHeight), Math.Min(_options.MaxRows, 48));
        if (!IsLoaded || !IsVisible || !_options.Enabled || _comments.Count == 0 ||
            ActualWidth < 32 || rows < 1 || alpha <= 0)
        {
            Release();
            return;
        }
        bool opacityChanged = _alpha != alpha;
        if (opacityChanged)
        {
            _alpha = alpha;
            foreach (var visual in _visible.Values) visual.Opacity = alpha;
            foreach (var visual in _prepared.Values) visual.Opacity = alpha;
        }
        var layout = new Layout(ActualWidth, rows, _options.Duration, _options.BlockedWords);
        // Moving the complete group should not remeasure text or change lane assignments, even while paused.
        double top = MarginTop + (available - rows * _rowHeight) * Finite(_options.Position, 0, 0, 1);
        double offset = Math.Round(top * dpi) / dpi;
        bool moved = _offsetY != offset;
        _offsetY = offset;
        if (_scheduler != null && _layout == layout)
        {
            if (moved || opacityChanged) Refresh(false);
            return;
        }
        _layout = layout;
        ResetPreparation();
        _scheduler = new DanmakuScheduler(_comments, _options, ActualWidth, rows, MeasureComment);
        _preview = new DanmakuScheduler(_comments, _options, ActualWidth, rows, MeasureComment);
        if (!_subscribed) ObservePlayback(Stopwatch.GetTimestamp());
        Refresh();
    }

    private static double Finite(double value, double fallback, double min, double max)
        => double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    private double WidthLimit(DanmakuMode mode) =>
        Math.Min(mode is DanmakuMode.Top or DanmakuMode.Bottom ? ActualWidth - 16 : ActualWidth * 2, 4096 / _pixelsPerDip);

    private FormattedText FormatComment(DanmakuComment comment)
    {
        if (_measured.TryGetValue(comment, out var existing)) return existing;
        var text = new FormattedText(comment.Text, Culture, FlowDirection.LeftToRight,
            Face, _size, Brushes.White, _pixelsPerDip)
        {
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis
        };
        // Cache scalar metrics, never the shaped runs of the entire video. A width that fits
        // both old and new viewports permits reusing the existing drawing during a resize.
        if (_naturalWidths.Count >= DanmakuScheduler.MaxVisible * 4) _naturalWidths.Clear();
        double naturalWidth = _naturalWidths[comment.Text] = text.Width;
        double limit = WidthLimit(comment.Mode);
        if (naturalWidth > limit) text.MaxTextWidth = limit;
        _measured.Add(comment, text);
        return text;
    }

    private double MeasureComment(DanmakuComment comment)
    {
        if (!_naturalWidths.TryGetValue(comment.Text, out double width) || width > WidthLimit(comment.Mode))
            width = FormatComment(comment).Width;
        return Math.Ceiling(width) + 8;
    }

    private void SetSubscription(bool enabled)
    {
        // Once DWM owns the movement, only arrivals, clock sync and removals
        // need a UI callback. Keeping WPF's continuous Rendering subscription
        // here wakes the entire transparent HWND and competes with input.
        bool native = enabled && Independent;
        if (_subscribed == enabled && _nativeTick.IsEnabled == native) return;
        if (_nativeTick.IsEnabled) _nativeTick.Stop();
        else if (_subscribed) CompositionTarget.Rendering -= OnFrame;
        _subscribed = enabled;
        if (native) _nativeTick.Start();
        else if (enabled) CompositionTarget.Rendering += OnFrame;
    }

    private bool ObservePlayback(long stamp) =>
        ReadSnapshot?.Invoke() is { Loaded: true } state &&
        _clock.Observe(state.Position, state.Paused || state.Buffering || state.Seeking,
            state.Speed, stamp, _subscribed);

    private void OnFrame(object? sender, EventArgs args)
    {
        if (!_subscribed || _nativeTick.IsEnabled || args is not RenderingEventArgs frame) return;
        Sample(frame.RenderingTime, Stopwatch.GetTimestamp());
    }

    private void Sample(TimeSpan frameTime, long stamp)
    {
        bool repositioned = ObservePlayback(stamp);
        // Record this timestamp even on a discontinuity, so another callback for
        // the same presentation cannot add wall time to the new anchor.
        if (_clock.Advance(frameTime, stamp, Independent) || repositioned) Refresh(repositioned);
    }

    private void Refresh(bool reset = true)
    {
        if (_scheduler == null || double.IsNaN(_clock.Position)) return;
        double seconds = _clock.Position - _delay;
        var sprites = _scheduler.Advance(seconds);
        if (reset) ResetPreparation();
        bool moving = false;
        foreach (ref readonly var sprite in sprites) moving |= sprite.Velocity != 0;
        if (!PresentIndependently(sprites, seconds, moving, reset)) PresentInWpf(sprites, seconds);
        if (_measured.Count != 0) _measured.Clear();
        // Start sampling just before an upcoming entry in an otherwise quiet
        // range. A distant gap, a paused player or a fixed title needs no loop.
        SetSubscription(!_clock.Paused && (moving || Upcoming(seconds)));
        if (_subscribed) QueuePreparation();
    }

    private bool Upcoming(double seconds)
    {
        int low = 0, high = _comments.Count;
        while (low < high)
        {
            int mid = low + (high - low) / 2;
            if (_comments[mid].Seconds <= seconds) low = mid + 1;
            else high = mid;
        }
        return low < _comments.Count && _comments[low].Seconds - seconds < .20 * _clock.Speed;
    }

    private bool PresentIndependently(ReadOnlySpan<DanmakuSprite> sprites, double seconds, bool moving, bool reset)
    {
        if (!_attempted && moving && !_clock.Paused && _outputWindow != 0)
        {
            _attempted = true;
            _starting = DanmakuComposition.StartAsync();
        }
        try
        {
            if (!moving || _clock.Paused)
            {
                _native?.Hide(clear: !moving);
                return false;
            }
            if (_starting is { IsCompleted: true } ready)
            {
                _starting = null;
                _native = ready.GetAwaiter().GetResult();
                _native?.Attach(_outputWindow);
            }
            if (_native == null) return false;
            _native.Configure(_size, _rowHeight, _pixelsPerDip);
            long before = _native.Entries;
            _native.Update(sprites, seconds, _clock.Stamp, _clock.Speed, _offsetY, _rowHeight, _alpha,
                RenderSize, _cutouts, reset);
            _entries += _native.Entries - before;
            if (_children.Count != 0)
            {
                _visible.Clear();
                _children.Clear();
                _prepared.Clear();
            }
            return true;
        }
        catch (Exception ex) when (DanmakuComposition.Unavailable(ex))
        {
            // A missing capability, target conflict or device removal must not
            // disable comments or interrupt video playback. Fall back in place.
            CloseComposition(failed: true);
            return false;
        }
    }

    private void CloseComposition(bool failed = false)
    {
        if (_starting is { } pending)
        {
            _starting = null;
            // The task owns only an unattached device. Never block shutdown on
            // a driver that is still initializing.
            _ = pending.ContinueWith(t => t.Result?.Dispose(), CancellationToken.None,
                TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        _native?.Dispose();
        _native = null;
        _attempted = failed;
    }

    private void ResetPreparation()
    {
        _warmup?.Abort();
        _warmup = null;
        _prepared.Clear();
        _native?.DiscardPrepared();
        _lastWarm = 0;
    }

    private void QueuePreparation()
    {
        if (_warmup != null || Stopwatch.GetElapsedTime(_lastWarm).TotalMilliseconds < 20) return;
        _warmup = Dispatcher.InvokeAsync(Prepare, DispatcherPriority.Background);
    }

    private void Prepare()
    {
        _warmup = null;
        if (!_subscribed || _preview == null || _clock.Paused) return;
        _lastWarm = Stopwatch.GetTimestamp();
        double seconds = _clock.Position - _delay;
        double horizon = Math.Clamp(.55 * _clock.Speed, .25, 1.2);
        var upcoming = _preview.Advance(seconds + horizon);
        if (Independent)
        {
            try { _native!.Prepare(upcoming, seconds); }
            catch (Exception ex) when (DanmakuComposition.Unavailable(ex))
            {
                CloseComposition(failed: true);
                Refresh();
            }
        }
        else
        {
            foreach (int index in _prepared.Keys)
                if (_comments[index].Seconds <= seconds) _prepared.Remove(index);
            int remaining = 6;
            foreach (ref readonly var sprite in upcoming)
            {
                if (sprite.Comment.Seconds <= seconds || _prepared.ContainsKey(sprite.Index)) continue;
                _prepared.Add(sprite.Index, CreateVisual(sprite));
                if (--remaining == 0 || Stopwatch.GetElapsedTime(_lastWarm).TotalMilliseconds >= 1) break;
            }
        }
        if (_measured.Count != 0) _measured.Clear();
    }

    private CommentVisual CreateVisual(in DanmakuSprite sprite) =>
        new(sprite.Index, FormatComment(sprite.Comment), sprite.Comment.Color, _alpha, _size, _rowHeight, sprite.Width);

    private void PresentInWpf(ReadOnlySpan<DanmakuSprite> sprites, double seconds)
    {
        _frame++;
        foreach (ref readonly var sprite in sprites)
        {
            if (!_visible.TryGetValue(sprite.Index, out var visual) || visual.LayoutWidth != sprite.Width ||
                (visual.TextLimit > 0 && visual.TextLimit != WidthLimit(sprite.Comment.Mode)))
            {
                if (visual != null) _children.Remove(visual);
                visual = _prepared.Remove(sprite.Index, out var prepared) ? prepared : CreateVisual(sprite);
                _entries++;
                _children.Add(visual);
                _visible[sprite.Index] = visual;
            }
            visual.Frame = _frame;
            visual.Offset = new Vector(sprite.LeftAt(seconds), _offsetY + sprite.Row * _rowHeight);
        }
        if (_children.Count != sprites.Length)
        {
            for (int i = _children.Count - 1; i >= 0; i--)
            {
                var child = (CommentVisual)_children[i];
                if (child.Frame == _frame) continue;
                _visible.Remove(child.Index);
                _children.RemoveAt(i);
            }
        }
    }

    private sealed class CommentVisual : DrawingVisual
    {
        // Only the immutable cache configuration is shared. Each visual keeps its own
        // text bitmap and can translate it by a fraction of a physical pixel.
        private static readonly BitmapCache TextCache = CreateCache();
        private static BitmapCache CreateCache()
        {
            var cache = new BitmapCache { EnableClearType = false, SnapsToDevicePixels = false };
            cache.Freeze();
            return cache;
        }

        public int Index { get; }
        public double LayoutWidth { get; }
        public double TextLimit { get; }
        public long Frame { get; set; }

        public CommentVisual(int index, FormattedText text, uint rgb, double alpha,
            double size, double rowHeight, double width)
        {
            Index = index;
            LayoutWidth = width;
            TextLimit = text.MaxTextWidth;
            VisualCacheMode = TextCache;
            Opacity = alpha;
            var color = Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            // Dark messages need a light outline to stay legible against video shadows.
            var outline = 3 * color.R + 6 * color.G + color.B < 600 ? Brushes.White : Brushes.Black;
            double stroke = Math.Clamp(size * 0.045, 0.9, 2.6);
            double x = (width - text.Width) / 2;
            double y = (rowHeight - text.Height) / 2;
            using var drawing = RenderOpen();
            // Cache the text run with a four-pass outline. Converting all glyphs to paths
            // during a dense seek costs several frames even when bitmaps are cached later.
            bool clip = text.Height + stroke * 2 > rowHeight;
            if (clip) drawing.PushClip(new RectangleGeometry(new Rect(0, 0, width, rowHeight)));
            text.SetForegroundBrush(outline);
            drawing.DrawText(text, new Point(x - stroke, y));
            drawing.DrawText(text, new Point(x + stroke, y));
            drawing.DrawText(text, new Point(x, y - stroke));
            drawing.DrawText(text, new Point(x, y + stroke));
            text.SetForegroundBrush(brush);
            drawing.DrawText(text, new Point(x, y));
            if (clip) drawing.Pop();
        }
    }
}
