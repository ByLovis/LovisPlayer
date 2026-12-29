using System.Windows.Automation;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace LovisPlayer.Desktop.Controls;

/// <summary>A single active recommendation, one pending image and at most one outgoing
/// visual. Changes to the artwork, metadata and playback target always commit together.</summary>
internal sealed class FeaturedCarousel : Grid
{
    private static readonly TimeSpan ReadTime = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan HeadStart = TimeSpan.FromSeconds(1.5);
    private readonly MainWindow _host;
    private readonly ScrollViewer _pageView;
    private readonly MainWindow.PageContent _page;
    private readonly MediaItem[] _items;
    private readonly ArtCache _cache;
    private readonly Func<MediaItem, Artwork?> _art;
    private readonly Func<MediaItem, Artwork?>? _logo;
    private readonly long[] _retryAfter;
    private readonly Func<MediaItem, Grid> _build;
    private readonly Grid _backdrop;
    private readonly Button _play;
    private readonly Button _detail;
    private readonly StackPanel _actions;
    private readonly TextBlock _playTitle = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly CancellationToken _lifetime;
    private readonly DispatcherTimer _advance = new(DispatcherPriority.Background) { Interval = ReadTime - HeadStart };
    private readonly Grid _frames = new() { ClipToBounds = true };
    private readonly List<Border> _segments = [];
    private readonly TranslateTransform _marker = new();
    private LiquidGlass? _strip;
    private CancellationTokenSource? _preparation;
    private CancellationTokenSource? _initial;
    private CancellationTokenSource? _warming;
    private int? _requested;
    private bool _foreground;
    private int _selected;
    private Image _cover = new BackdropImage();
    private Grid _slide;
    internal ImageSource? CurrentCover => _cover.Source;
    private Grid? _outgoing;
    private Image? _fadingCover;

    internal FeaturedCarousel(MainWindow host, ScrollViewer pageView, MainWindow.PageContent page,
        MainWindow.SpotlightStage stage, MediaItem[] items, ArtCache cache, Func<MediaItem, Artwork?> art,
        Func<MediaItem, Grid> build, Action<MediaItem> play, Action<MediaItem> details,
        CancellationToken lifetime, Func<MediaItem, Artwork?>? logo = null)
    {
        _host = host;
        _pageView = pageView;
        _page = page;
        _items = items;
        _cache = cache;
        _art = art;
        _logo = logo;
        _retryAfter = new long[items.Length];
        _build = build;
        _lifetime = lifetime;
        _selected = Math.Max(0, Array.FindIndex(items, i => i.Id == page.FeaturedId));
        if (page.FeaturedId == items[_selected].Id) _cover.Source = page.PreviousCover;
        page.PreviousCover = null;
        _page.FeaturedId = items[_selected].Id;
        _backdrop = stage.Backdrop.Covers;
        _backdrop.Children.Add(_cover);
        Children.Add(stage);
        _slide = build(items[_selected]);
        _frames.Children.Add(_slide);
        Children.Add(_frames);

        // Keep a single pair of controls, including their input and accessibility
        // identities. A slide commits the text, image and action target together.
        _play = Btn("", () => { if (ClaimInteraction()) play(_items[_selected]); }, "SpotlightPlay");
        _play.Width = 144;
        _play.Content = Row(Icon(Glyph.PlaySolid, 16).Space(right: 8), _playTitle);
        _detail = Btn("查看详情", () => { if (ClaimInteraction()) details(_items[_selected]); }, "Frost", Glyph.Info);
        _detail.Width = 124;
        _detail.Height = 44;
        _detail.Padding = new(16, 8, 16, 8);
        _actions = Row(_play, _detail.Space(left: 12));
        _actions.RenderTransform = host.RailSlide;
        _actions.VerticalAlignment = VerticalAlignment.Bottom;
        _actions.HorizontalAlignment = HorizontalAlignment.Left;
        Children.Add(_actions);
        // Protect a changing play/detail target while the user is aiming at it.
        // Resting on artwork or the pager should not stop automatic rotation.
        _actions.MouseEnter += (_, _) => Schedule();
        _actions.MouseLeave += (_, _) => Schedule();
        IsMouseCaptureWithinChanged += (_, _) => Schedule();
        UpdateAction();
        SizeChanged += (_, _) => AlignControls();

        if (items.Length > 1) BuildControls();

        _advance.Tick += (_, _) =>
        {
            _advance.Stop();
            if (!CanAdvance) return;
            if (_page.NeedsNewRecommendations && _host.Page == _page)
            {
                _host.ScheduleProgressRefresh();
                Schedule();
            }
            else _ = PrepareAsync(_selected + 1, 1, automatic: true);
        };
        Loaded += Attach;
        Unloaded += Detach;
        IsVisibleChanged += (_, _) => RefreshVisibility();

        PreviewKeyDown += (_, e) =>
        {
            if (_items.Length > 1 && e.Key is Key.Left or Key.Right && Keyboard.Modifiers == ModifierKeys.None)
            {
                e.Handled = true;
                if (!e.IsRepeat) MoveBy(e.Key == Key.Left ? -1 : 1);
            }
        };
    }

    internal static double ActionsBottom(double height) => Math.Clamp(Math.Round(height * .19 / 4) * 4, 72, 120);

    internal void AlignControls()
    {
        double edge = _host.PageGutter;
        _actions.Margin = new(_host.ExpandedInset + edge, 0, 0, ActionsBottom(ActualHeight));
        if (_strip != null) _strip.Margin = new(0, 0, edge, 24);
    }

    private void UpdateAction()
    {
        var item = _items[_selected];
        string caption = item.IsSeries ? "选集播放" : item.Resume > 0 ? "继续播放" : "播放";
        _playTitle.Text = caption;
        AutomationProperties.SetName(_play, caption);
        AutomationProperties.SetHelpText(_play, item.Title);
        AutomationProperties.SetHelpText(_detail, item.Title);
    }

    internal bool RotationPending => _advance.IsEnabled || (_requested == null && _preparation != null);

    private bool Mounted => IsLoaded && !_lifetime.IsCancellationRequested && ReferenceEquals(_pageView.Content, _page);

    private bool ClaimInteraction()
    {
        if (!Mounted || !IsVisible || _host.WindowState == WindowState.Minimized) return false;
        // An automation client may invoke a button without any preview key or pointer event.
        _host.ClaimVisiblePage();
        return true;
    }

    // Reduced motion suppresses the transition in Present, not the next recommendation.
    private bool CanAdvance => _items.Length > 1 && _foreground && Mounted && IsVisible &&
        _host.WindowState != WindowState.Minimized && !_actions.IsMouseOver && !IsMouseCaptureWithin &&
        _pageView.VerticalOffset < Math.Max(1, ActualHeight * .42);

    private void BuildControls()
    {
        var row = Row();
        var previous = Symbol(Glyph.Left, "上一个推荐", () => MoveBy(-1), 12);
        var next = Symbol(Glyph.Right, "下一个推荐", () => MoveBy(1), 12);
        row.Children.Add(previous);
        var indicators = new Grid();
        var targets = Row();
        indicators.Children.Add(targets);
        indicators.Children.Add(new Border
        {
            Width = 16,
            Height = 4,
            CornerRadius = new(2),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Background = ColorOf("Accent"),
            RenderTransform = _marker,
            Margin = new(3, 0, 0, 0)
        });
        row.Children.Add(indicators);
        for (int i = 0; i < _items.Length; i++)
        {
            int index = i;
            var segment = new Border { Width = 16, Height = 2, CornerRadius = new(1), HorizontalAlignment = HorizontalAlignment.Center };
            var select = LinkTo(segment, $"推荐 {i + 1}，{_items[i].Title}",
                () => _ = PrepareAsync(index, index < _selected ? -1 : 1, automatic: false));
            select.ToolTip = _items[i].Title;
            select.Width = 22;
            select.Height = 34;
            _segments.Add(segment);
            targets.Children.Add(select);
        }
        row.Children.Add(next);
        var strip = _strip = new LiquidGlass { Radius = Corners.Panel };
        strip.Children.Add(row.Space(4, 4, 4, 4));
        strip.HorizontalAlignment = HorizontalAlignment.Right;
        strip.VerticalAlignment = VerticalAlignment.Bottom;
        Children.Add(strip.Space(right: 32, bottom: 24));
        UpdateControls();
    }

    private void UpdateControls()
    {
        double from = _marker.X, to = _selected * 22;
        _marker.X = to;
        if (IsLoaded && SystemParameters.ClientAreaAnimation && Math.Abs(from - to) > .5)
            _marker.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(325))
            {
                EasingFunction = new BackEase { Amplitude = .68, EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            });
        for (int i = 0; i < _segments.Count; i++)
        {
            var segment = _segments[i];
            segment.Background = ColorOf(i == _requested ? "Accent" : "#54FFFFFF");
            AutomationProperties.SetItemStatus((Button)segment.Parent, i == _selected ? "当前推荐" : "");
        }
    }

    private void Attach(object sender, RoutedEventArgs args)
    {
        _host.Activated += Activated;
        _host.Deactivated += Deactivated;
        _host.StateChanged += HostStateChanged;
        _pageView.ScrollChanged += Scrolled;
        _foreground = _host.IsActive;
        RefreshVisibility();
    }

    private void Detach(object sender, RoutedEventArgs args)
    {
        _host.Activated -= Activated;
        _host.Deactivated -= Deactivated;
        _host.StateChanged -= HostStateChanged;
        _pageView.ScrollChanged -= Scrolled;
        _foreground = false;
        Suspend();
    }

    private void RefreshVisibility()
    {
        if (!IsLoaded) return;
        if (!IsVisible || _host.WindowState == WindowState.Minimized || !Mounted)
        {
            Suspend();
            return;
        }
        if (_cover.Source is not BitmapSource && _initial == null) _ = LoadInitialAsync();
        Schedule();
    }

    private void Suspend()
    {
        // Playback hides the library without unloading it. Release even a manual
        // selection so a slow response cannot replace the title under the player.
        _advance.Stop();
        CancelPreparation();
        _warming?.Cancel();
        _initial?.Cancel();
        _initial = null;
        _marker.BeginAnimation(TranslateTransform.XProperty, null);
        UpdateControls();
        FinishTransition();
    }

    private async Task LoadInitialAsync()
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        _initial = request;
        var cover = _cover;
        try
        {
            await Poster.LoadAsync(cover, _art(_items[_selected]), _cache, request.Token);
            if (!request.IsCancellationRequested && Mounted && cover == _cover && cover.Source == null)
                cover.Source = Fallback();
        }
        finally
        {
            if (_initial == request) _initial = null;
        }
    }

    private static ImageSource Fallback() => new DrawingImage(new GeometryDrawing(
        ColorOf("LibraryBackdrop"), null, new RectangleGeometry(new Rect(0, 0, 16, 9))));

    private async Task WarmLogoAsync(Artwork logo, CancellationToken preparation)
    {
        // A slow logo can finish after Present. Keep its reader cancellable on detach
        // or supersession, independently of the main artwork reader.
        using var reader = CancellationTokenSource.CreateLinkedTokenSource(_lifetime, preparation);
        _warming = reader;
        try { await _cache.GetAsync(logo, reader.Token); }
        catch (OperationCanceledException) when (reader.IsCancellationRequested) { }
        finally { if (_warming == reader) _warming = null; }
    }

    private void Activated(object? sender, EventArgs args) => SetForeground(true);
    private void Deactivated(object? sender, EventArgs args) => SetForeground(false);
    private void HostStateChanged(object? sender, EventArgs args) => RefreshVisibility();

    internal void SetForeground(bool active)
    {
        _foreground = active;
        Schedule();
    }

    private void Scrolled(object sender, ScrollChangedEventArgs args)
    {
        if (args.OriginalSource == _pageView && args.VerticalChange != 0) Schedule();
    }

    private void Schedule()
    {
        if (_requested != null) return;
        if (!CanAdvance)
        {
            _advance.Stop();
            CancelPreparation();
            return;
        }
        // Small scroll changes within the visible hero must not reset the clock.
        if (!_advance.IsEnabled && _preparation == null) _advance.Start();
    }

    private void CancelPreparation()
    {
        var previous = _preparation;
        _preparation = null;
        _requested = null;
        previous?.Cancel();
    }

    private void MoveBy(int delta) => _ = PrepareAsync((_requested ?? _selected) + delta, delta, automatic: false);

    private async Task PrepareAsync(int index, int direction, bool automatic)
    {
        if (!automatic && !ClaimInteraction()) return;
        _advance.Stop();
        CancelPreparation();
        index = (index + _items.Length) % _items.Length;
        if (!Mounted) return;
        if (index == _selected) { UpdateControls(); Schedule(); return; }

        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        _preparation = request;
        if (!automatic) { _requested = index; UpdateControls(); }
        try
        {
            // Decode just the next image near the end of the interval. A slow response
            // leaves the current title and its actions intact until the replacement is ready.
            var minimum = automatic ? Task.Delay(HeadStart, request.Token) : Task.CompletedTask;
            BitmapSource? bitmap = null;
            // Keep a working cover during automatic rotation. Try at most one pass
            // through the other recommendations, and back off broken URLs for a minute.
            while (true)
            {
                if (!automatic || Environment.TickCount64 >= _retryAfter[index])
                {
                    _warming?.Cancel();
                    if (_logo?.Invoke(_items[index]) is { } logo) _ = WarmLogoAsync(logo, request.Token);
                    bitmap = _art(_items[index]) is { } art ? await _cache.GetAsync(art, request.Token) : null;
                    if (_preparation != request || request.IsCancellationRequested || !Mounted) return;
                    _retryAfter[index] = bitmap == null ? Environment.TickCount64 + 60_000 : 0;
                }
                if (!automatic || bitmap != null || _cover.Source is not BitmapSource) break;
                _warming?.Cancel();
                index = (index + 1) % _items.Length;
                if (index == _selected) return;
            }
            await minimum;
            if (_preparation != request || request.IsCancellationRequested || !Mounted ||
                (automatic && !CanAdvance)) return;
            Present(index, direction, bitmap ?? Fallback());
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (_preparation == request)
            {
                _preparation = null;
                _requested = null;
                UpdateControls();
                Schedule();
            }
        }
    }

    private void Present(int index, int direction, ImageSource bitmap)
    {
        _initial?.Cancel();
        FinishTransition();
        var item = _items[index];
        _selected = index;
        _page.FeaturedId = item.Id;
        UpdateAction();
        _fadingCover = _cover;
        _outgoing = _slide;
        _outgoing.IsHitTestVisible = false;
        _outgoing.IsEnabled = false;
        _cover = new BackdropImage { Source = bitmap };
        _backdrop.Children.Add(_cover);
        _slide = _build(item);
        _frames.Children.Add(_slide);
        if (!SystemParameters.ClientAreaAnimation || !IsVisible)
        {
            FinishTransition();
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(460);
        // The canvas never moves. Pan a slightly oversized image inside it, with
        // the same clock as the incoming copy. Neither edge can expose a gap.
        double travel = Math.Clamp(ActualWidth * .032, 20, 68);
        var zoom = new ScaleTransform();
        var pan = new TranslateTransform();
        _cover.RenderTransformOrigin = new(.5, .5);
        _cover.RenderTransform = new TransformGroup { Children = { zoom, pan } };
        double scale = 1 + 2 * travel / Math.Max(1, ActualWidth);
        var zoomIn = new DoubleAnimation(scale, 1, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
        zoom.BeginAnimation(ScaleTransform.ScaleXProperty, zoomIn);
        zoom.BeginAnimation(ScaleTransform.ScaleYProperty, zoomIn);
        pan.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(direction * travel, 0, duration)
        { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        var shift = new TranslateTransform();
        _slide.RenderTransform = shift;
        shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(direction * 24, 0, duration)
        { EasingFunction = ease, FillBehavior = FillBehavior.Stop });

        _outgoing.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200))
        { EasingFunction = ease });
        // Keep the contrast wash fixed while only the two pieces of copy fade.
        // A delayed BeginTime would expose the new text before its first frame.
        var copy = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
        copy.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, TimeSpan.Zero));
        copy.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, TimeSpan.FromMilliseconds(104)));
        copy.KeyFrames.Add(new EasingDoubleKeyFrame(1, TimeSpan.FromMilliseconds(420), ease));
        _slide.BeginAnimation(OpacityProperty, copy);
        var incoming = _cover;
        var reveal = new DoubleAnimation(0, 1, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
        reveal.Completed += (_, _) => { if (_cover == incoming) FinishTransition(); };
        _cover.BeginAnimation(OpacityProperty, reveal);
    }

    private void FinishTransition()
    {
        if (_outgoing == null) return;
        _outgoing.BeginAnimation(OpacityProperty, null);
        _frames.Children.Remove(_outgoing);
        _outgoing = null;
        _backdrop.Children.Remove(_fadingCover!);
        _fadingCover = null;
        _slide.BeginAnimation(OpacityProperty, null);
        _slide.RenderTransform = Transform.Identity;
        _cover.BeginAnimation(OpacityProperty, null);
        _cover.RenderTransform = Transform.Identity;
    }
}
