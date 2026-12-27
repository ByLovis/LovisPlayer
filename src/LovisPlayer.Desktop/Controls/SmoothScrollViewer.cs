using System.Diagnostics;

namespace LovisPlayer.Desktop.Controls;

/// <summary>Only smooth physical wheel scrolling. Keep WPF's native panning, logical
/// item scrolling, keyboard commands and programmatic position restoration intact.</summary>
internal sealed class SmoothScrollViewer : ScrollViewer
{
    private readonly SmoothScrollMotion _motion;

    public SmoothScrollViewer()
    {
        _motion = new(this, horizontal: false);
        IsVisibleChanged += (_, _) => { if (!IsVisible) _motion.Cancel(); };
        Unloaded += (_, _) => _motion.Cancel();
        PreviewMouseDown += (_, _) => _motion.Cancel();
        PreviewTouchDown += (_, _) => _motion.Cancel();
        PreviewKeyDown += (_, _) => _motion.Cancel();
    }

    internal bool IsAnimating => _motion.IsAnimating;
    internal void StopMotion() => _motion.Cancel();

    protected override void OnContentChanged(object oldContent, object newContent)
    {
        _motion.Cancel();
        base.OnContentChanged(oldContent, newContent);
    }

    internal void ForwardWheel(MouseWheelEventArgs e) => OnMouseWheel(e);

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (e.Handled || e.Delta == 0 || VerticalScrollBarVisibility == ScrollBarVisibility.Disabled) return;
        if (CanContentScroll)
        {
            base.OnMouseWheel(e);
            return;
        }
        // Handle the bubbling event, after nested shelves, menus and editors had first refusal.
        // At either end leave it unhandled so the enclosing viewer can scroll.
        double step = WheelStep(SystemParameters.WheelScrollLines, ViewportHeight);
        if (step > 0 && _motion.WheelBy(-e.Delta, step, ScrollableHeight)) e.Handled = true;
    }

    internal static double WheelStep(int lines, double viewport) =>
        lines < 0 ? viewport : Math.Min(viewport, lines * 24d);
}

/// <summary>One frame clock per moving viewport. The exact solution for three
/// cascaded lags preserves position, velocity and acceleration across wheel ticks.</summary>
internal sealed class SmoothScrollMotion
{
    private const double Frequency = 28;
    private readonly ScrollViewer _view;
    private readonly bool _horizontal;
    private double _position, _target, _input, _lead, _epsilon;
    private double _requested = double.NaN;
    private long _lastFine, _started;
    private DispatcherOperation? _fine;
    private TimeSpan? _frame;
    private Window? _window;
    private ScrollContentPresenter? _presenter;

    internal SmoothScrollMotion(ScrollViewer view, bool horizontal)
    {
        _view = view;
        _horizontal = horizontal;
        view.ScrollChanged += Scrolled;
    }

    internal bool IsAnimating { get; private set; }
    private double Actual => _horizontal ? _view.HorizontalOffset : _view.VerticalOffset;
    private double Limit => _horizontal ? _view.ScrollableWidth : _view.ScrollableHeight;

    // ScrollViewer queues position changes until layout. Multiple touchpad messages in
    // one dispatcher turn must accumulate against the last request, not the old offset.
    internal double Destination => IsAnimating || _fine != null ? _target : double.IsFinite(_requested) ? _requested : Actual;

    internal bool WheelBy(int delta, double step, double limit)
    {
        if (delta == 0 || step <= 0 || limit <= 0) return false;
        int detent = Mouse.MouseWheelDeltaForOneLine;
        long now = Stopwatch.GetTimestamp();
        if (delta % detent != 0) _lastFine = now;
        // A trackpad stream can occasionally contain a full 120-unit packet.
        bool precision = _lastFine != 0 && Stopwatch.GetElapsedTime(_lastFine, now).TotalMilliseconds < 100;
        bool reverse = IsAnimating && (_target - _position) * delta < 0;
        double start = IsAnimating && (precision || reverse) ? _position : Destination;
        double end = Math.Clamp(start + step * delta / detent, 0, limit);
        if (Math.Abs(end - start) < .001)
        {
            if (reverse) Cancel();
            return reverse;
        }
        // A gesture can cross from the page into a shelf or a nested list. Once
        // the child accepts it, do not let the page coast out from under it.
        if (!IsAnimating && _fine == null && _view.IsLoaded)
            for (var parent = VisualTreeHelper.GetParent(_view); parent != null; parent = VisualTreeHelper.GetParent(parent))
            {
                if (parent is not SmoothScrollViewer outer) continue;
                if (outer.IsAnimating) outer.StopMotion();
                break;
            }
        if (precision)
        {
            if (IsAnimating) Cancel();
            _target = end;
            // Collapse a burst of high-resolution packets into one layout request.
            // Preserve the full fractional distance and introduce no artificial inertia.
            _fine ??= _view.Dispatcher.InvokeAsync(CommitFine, DispatcherPriority.Render);
        }
        else MoveTo(end);
        return true;
    }

    private void CommitFine()
    {
        _fine = null;
        Request(Math.Clamp(_target, 0, Limit));
    }

    internal void MoveTo(double end)
    {
        var window = _window ?? Window.GetWindow(_view);
        if (!SystemParameters.ClientAreaAnimation || !_view.IsVisible || !_view.IsLoaded ||
            window?.WindowState == WindowState.Minimized)
        {
            Jump(end);
            return;
        }
        if (!IsAnimating) _position = Destination;
        _fine?.Abort();
        _fine = null;
        double distance = end - _position;
        if (Math.Abs(distance) < .25)
        {
            Jump(end);
            return;
        }
        // Give the first tick and a reversal immediate feedback. Thereafter the
        // first stage spreads discrete wheel impulses across successive frames.
        if (!IsAnimating || _frame == null || (_target - _position) * distance <= 0)
        {
            _input = end;
            _lead = _position + .18 * distance;
        }
        else
        {
            // A shorter destination (for example, an arrow during a swipe)
            // must not let the intermediates carry the viewport past that point.
            double min = Math.Min(end, _position), max = Math.Max(end, _position);
            _input = Math.Clamp(_input, min, max);
            _lead = Math.Clamp(_lead, min, max);
        }
        _target = end;
        if (IsAnimating) return;
        var dpi = VisualTreeHelper.GetDpi(_view);
        _epsilon = .45 / (_horizontal ? dpi.DpiScaleX : dpi.DpiScaleY);
        _started = Stopwatch.GetTimestamp();
        _frame = null;
        IsAnimating = true;
        _presenter = _view.Template?.FindName("PART_ScrollContentPresenter", _view) as ScrollContentPresenter;
        _window = window;
        if (_window != null) _window.StateChanged += WindowStateChanged;
        CompositionTarget.Rendering += Render;
    }

    internal void Jump(double offset)
    {
        Cancel();
        Request(offset);
    }

    internal void Cancel()
    {
        _fine?.Abort();
        _fine = null;
        _requested = double.NaN;
        if (!IsAnimating) return;
        IsAnimating = false;
        _presenter = null;
        CompositionTarget.Rendering -= Render;
        if (_window != null) _window.StateChanged -= WindowStateChanged;
        _window = null;
    }

    private void WindowStateChanged(object? sender, EventArgs e)
    {
        if (_window?.WindowState == WindowState.Minimized) Cancel();
    }

    private void Request(double offset)
    {
        _requested = offset;
        // The physical presenter already implements pixel scrolling. During a
        // wheel animation avoid allocating and queueing one command per frame.
        // Final positions, direct positioning and other templates use the viewer.
        if (_presenter?.ScrollOwner == _view)
        {
            if (_horizontal) _presenter.SetHorizontalOffset(offset);
            else _presenter.SetVerticalOffset(offset);
            return;
        }
        if (_horizontal) _view.ScrollToHorizontalOffset(offset);
        else _view.ScrollToVerticalOffset(offset);
    }

    private void Scrolled(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource != _view) return;
        if ((_horizontal ? e.HorizontalChange : e.VerticalChange) == 0) return;
        // A scrollbar drag, focus change or navigation can move the viewport
        // independently. Never pull it back to the previous animation's target.
        if (!double.IsFinite(_requested) || Math.Abs(Actual - _requested) > .75) Cancel();
        _requested = double.NaN;
    }

    private void Render(object? sender, EventArgs e)
    {
        if (!IsAnimating || e is not RenderingEventArgs args || _frame == args.RenderingTime) return;
        double dt = _frame is { } previous ? (args.RenderingTime - previous).TotalSeconds
            : Math.Max(1d / 240, Stopwatch.GetElapsedTime(_started).TotalSeconds);
        _frame = args.RenderingTime;
        _target = Math.Clamp(_target, 0, Limit);
        if (dt <= 0 || dt >= .3 || !SystemParameters.ClientAreaAnimation)
        {
            Jump(_target);
            return;
        }
        // Integrate all three stages over the same elapsed interval, even after
        // a missed frame. In-place per-frame interpolation depends on monitor Hz.
        double q = Frequency * dt, decay = Math.Exp(-q);
        double a = _target - _input, b = _target - _lead, distance = _target - _position;
        double remaining = (distance + q * (b + .5 * q * a)) * decay;
        if (remaining * distance <= 0 || Math.Abs(remaining) < _epsilon)
        {
            Jump(_target);
            return;
        }
        _input = _target - a * decay;
        _lead = _target - (b + q * a) * decay;
        _position = _target - remaining;
        Request(_position);
    }
}
