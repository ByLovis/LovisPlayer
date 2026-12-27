using System.Windows.Media.Animation;

namespace LovisPlayer.Desktop.Controls;

/// <summary>One pointer sample for all panes in a window. Only library windows
/// and dialogs own a visible disc. Video controls receive local reflections
/// without drawing a layer of light across the picture.</summary>
internal sealed class PointerLight : Canvas
{
    private const double Radius = 54; // DIPs, independent of monitor scaling
    private readonly TranslateTransform _translation = new();
    private readonly Border? _disc;
    private readonly HoverUpdate? _hover;
    private readonly HashSet<LiquidGlass> _panes = [];
    private DispatcherOperation? _pending;
    private Point _next;
    private bool _lit;

    public PointerLight() : this(null) { }

    internal PointerLight(HoverUpdate? hover)
    {
        IsHitTestVisible = false;
        Focusable = false;
        ClipToBounds = true;
        _hover = hover;
        if (hover != null) return;
        var diffuse = new RadialGradientBrush();
        void Stop(byte alpha, double position) =>
            diffuse.GradientStops.Add(new(Color.FromArgb(alpha, 251, 252, 255), position));
        Stop(31, 0);
        Stop(23, .085);
        Stop(15, .24);
        Stop(7, .51);
        Stop(2, .76);
        Stop(0, 1);
        diffuse.Freeze();
        _disc = new Border
        {
            Width = 2 * Radius,
            Height = 2 * Radius,
            Background = diffuse,
            RenderTransform = _translation,
            Opacity = 0
        };
        Children.Add(_disc);
    }

    internal void Attach(Window host)
    {
        host.AddHandler(PreviewMouseMoveEvent, new MouseEventHandler(Move), true);
        host.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => Refresh()), true);
        host.SizeChanged += (_, _) => Refresh();
        host.MouseLeave += (_, _) => Extinguish();
        host.Deactivated += (_, _) => Extinguish(immediate: true);
        host.IsVisibleChanged += (_, _) => { if (!host.IsVisible) Extinguish(immediate: true); };
        host.StateChanged += (_, _) => { if (host.WindowState == WindowState.Minimized) Extinguish(immediate: true); };
        host.Closed += (_, _) => Extinguish(immediate: true);
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == LiquidGlass.AppearanceProperty || e.Property == LiquidGlass.RevisionProperty)
            Extinguish(immediate: true);
    }

    private void Move(object sender, MouseEventArgs args)
    {
        if (args.StylusDevice != null) return;
        Track(args.GetPosition(this));
    }

    internal void Track(Point position)
    {
        if (!IsVisible || !LiquidGlass.CanIlluminate(this) || position.X < 0 || position.X > ActualWidth ||
            position.Y < 0 || position.Y > ActualHeight)
        {
            Extinguish();
            return;
        }
        _next = position;
        Schedule();
    }

    private void Schedule()
    {
        if (_hover != null) _hover.Request(Show);
        else _pending ??= Dispatcher.InvokeAsync(Show, DispatcherPriority.Render);
    }

    internal void Connect(LiquidGlass pane)
    {
        _panes.Add(pane);
        Refresh();
    }

    internal void Disconnect(LiquidGlass pane)
    {
        _panes.Remove(pane);
        if (_panes.Count == 0 && _disc == null) Extinguish(immediate: true);
    }

    internal void Refresh()
    {
        if (_lit) Schedule();
    }

    private void Show()
    {
        _pending = null;
        if (_disc != null)
        {
            _translation.X = _next.X - Radius;
            _translation.Y = _next.Y - Radius;
        }
        // A single input sample lights every nearby pane, including a neighbour
        // across the gap between two buttons. No per-control mouse polling.
        foreach (var pane in _panes)
            if (pane.IsVisible && pane.IsLoaded)
                pane.Reflect(TranslatePoint(_next, pane));
        if (_lit) return;
        _lit = true;
        Fade(1, 105);
    }

    internal void Extinguish(bool immediate = false)
    {
        _hover?.Cancel(Show);
        _pending?.Abort();
        _pending = null;
        if (!_lit && !immediate) return;
        _lit = false;
        foreach (var pane in _panes) pane.Dim(immediate);
        if (_disc == null) return;
        if (!immediate) Fade(0, 175);
        else
        {
            _disc.BeginAnimation(OpacityProperty, null);
            _disc.Opacity = 0;
        }
    }

    private void Fade(double target, int duration)
    {
        if (_disc == null) return;
        double start = _disc.Opacity;
        _disc.Opacity = target;
        _disc.BeginAnimation(OpacityProperty, new DoubleAnimation(start, target, TimeSpan.FromMilliseconds(duration))
        { FillBehavior = FillBehavior.Stop });
    }
}
