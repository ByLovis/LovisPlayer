using System.Windows.Automation;
using System.Windows.Interop;

namespace LovisPlayer.Desktop.Controls;

/// <summary>A single virtualized row with a small buffer beyond each edge.</summary>
internal sealed partial class HorizontalShelf : Grid
{
    private static readonly DependencyProperty CenterActionProperty = DependencyProperty.RegisterAttached(
        "CenterAction", typeof(FrameworkElement), typeof(HorizontalShelf));

    internal static void RegisterCenterAction(Button card, FrameworkElement action) =>
        card.SetValue(CenterActionProperty, action);

    // The outer page owns the wheel when the shelf reaches its edge, or when horizontal scrolling is opt-in.
    private sealed class Viewport : ScrollViewer
    {
        protected override void OnMouseWheel(MouseWheelEventArgs e) { }
    }

    private sealed class Strip : Panel
    {
        public double Extent, Cell;

        protected override Size MeasureOverride(Size availableSize)
        {
            double height = 0;
            foreach (UIElement child in InternalChildren)
            {
                child.Measure(new Size(Cell, double.PositiveInfinity));
                height = Math.Max(height, child.DesiredSize.Height);
            }
            return new(Extent, height);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            foreach (UIElement child in InternalChildren)
                child.Arrange(new Rect(Canvas.GetLeft(child), 0, Cell, finalSize.Height));
            return finalSize;
        }
    }

    // Keep the strip's moving origin fractional on scaled screens. Each card
    // still performs its own text and icon layout on the device pixel grid.
    private readonly Strip _strip = new() { UseLayoutRounding = false };
    private readonly Viewport _view = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        Focusable = false,
        PanningMode = PanningMode.HorizontalOnly,
        CanContentScroll = false
    };
    private readonly SmoothScrollMotion _motion;
    private readonly Dictionary<int, Button> _items = [];
    private readonly int _count, _initial;
    private readonly Func<int, Button> _create;
    private readonly Button _previous, _next;
    private FrameworkElement? _leftAction, _rightAction;
    private readonly TranslateTransform _arrowAxis = new();
    private readonly bool _wheel;
    private readonly double _targetWidth, _gap;
    private double _width, _stride, _restore = double.NaN;
    private int _columns, _first = -1, _last = -1, _anchor;
    private bool _hasViewport;
    private HwndSource? _source;

    public HorizontalShelf(int count, Func<int, Button> create, double targetWidth, int initialIndex = 0,
        bool wheel = true, double gap = 16)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(targetWidth);
        ArgumentOutOfRangeException.ThrowIfNegative(gap);
        _count = count;
        _create = create;
        _targetWidth = targetWidth;
        _anchor = _initial = Math.Clamp(initialIndex, 0, count - 1);
        _wheel = wheel;
        _gap = gap;
        _motion = new(_view, horizontal: true);
        ClipToBounds = true;
        Background = Brushes.Transparent;
        _view.Content = _strip;
        Children.Add(_view);
        _previous = Arrow(-1);
        _next = Arrow(1);
        _view.ScrollChanged += (_, e) =>
        {
            if (e.OriginalSource != _view || _stride <= 0) return;
            _hasViewport = _view.ViewportWidth > 0;
            Realize(_view.HorizontalOffset);
            UpdateTabStop();
            UpdateArrows();
        };
        MouseEnter += (_, _) => { UpdateArrows(true); AttachWheel(); };
        MouseLeave += (_, _) => { UpdateArrows(false); DetachWheel(); };
        IsKeyboardFocusWithinChanged += (_, _) => UpdateArrows();
        PreviewTouchDown += (_, _) => _motion.Cancel();
        IsVisibleChanged += (_, _) => { if (!IsVisible) _motion.Cancel(); };
        Loaded += (_, _) =>
        {
            if (IsMouseOver) AttachWheel();
            if (double.IsFinite(_restore) && _stride > 0) Jump(Math.Clamp(_restore * _stride, 0, Limit));
            _restore = double.NaN;
        };
        Unloaded += (_, _) =>
        {
            if (_stride > 0) _restore = Target / _stride;
            _motion.Cancel();
            DetachWheel();
        };
    }

    private Button Arrow(int direction)
    {
        bool left = direction < 0;
        var button = Btn(left ? "上一组" : "下一组", () => Step(direction), "ShelfAction");
        button.Content = Icon(left ? Glyph.Left : Glyph.Right, 17, "Text");
        button.HorizontalAlignment = left ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        button.VerticalAlignment = VerticalAlignment.Center;
        // Keep paging on the outside edge. Even on a 118 DIP poster this leaves
        // the full 44 DIP play target free, with a gap on either side.
        button.RenderTransform = _arrowAxis;
        button.Width = 34;
        button.Height = 52;
        button.Focusable = false;
        button.Visibility = Visibility.Hidden;
        Children.Add(button);
        return button;
    }

    internal double LeadingIndex => _stride > 0 ? Target / _stride : 0;

    internal void RestoreLeadingIndex(double index)
    {
        if (!double.IsFinite(index)) return;
        _restore = Math.Clamp(index, 0, _count - 1);
    }

    private double Limit => Math.Max(0, _strip.Extent - _width);
    private double Target => _motion.Destination;

    protected override Size MeasureOverride(Size constraint)
    {
        double width = double.IsFinite(constraint.Width) ? constraint.Width : _targetWidth;
        if (width > 0 && Math.Abs(_width - width) > .01)
        {
            // An outer scrollbar can trigger several measures before the first offset is committed.
            // Honor the initial index until a viewport exists, then preserve its leading card.
            double previous = double.IsFinite(_restore) ? _restore : _hasViewport ? Math.Round(Target / _stride) : -1;
            _motion.Cancel();
            _width = width;
            _columns = Math.Clamp((int)((width + _gap) / (_targetWidth + _gap)), 1, 16);
            _stride = (width + _gap) / _columns;
            _strip.Cell = _stride - _gap;
            _strip.Extent = _stride * _count - _gap;
            double start = previous >= 0 ? previous : _initial - (_columns - 1) / 2;
            double offset = Math.Clamp(_stride * start, 0, Limit);
            _first = -1;
            Realize(offset);
            _strip.InvalidateMeasure();
            _view.ScrollToHorizontalOffset(offset);
        }
        return base.MeasureOverride(constraint);
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        var arranged = base.ArrangeOverride(arrangeSize);
        // Align to the image itself. Single-line episodes and two-line posters
        // have different captions, especially at fractional DPI.
        if (_strip.Children.Count > 0 && _strip.Children[0] is Button { Content: StackPanel body } &&
            body.Children.Count > 0 && body.Children[0] is RatioBox frame)
        {
            double scale = VisualTreeHelper.GetDpi(this).DpiScaleY;
            double y = (frame.RenderSize.Height - arranged.Height) * .5;
            _arrowAxis.Y = Math.Round(y * scale) / scale;
        }
        return arranged;
    }

    private void Realize(double offset)
    {
        // Retain a card until it is well outside the viewport. The distinct
        // enter/exit thresholds keep a few touchpad pixels at a cell boundary
        // from repeatedly cancelling and recreating the same artwork reader.
        double firstEdge = offset / _stride, lastEdge = (offset + _width) / _stride;
        bool resized = _first < 0;
        int first = !resized && firstEdge - _first is >= .70 and <= 2.05
            ? _first : Math.Max(0, (int)Math.Floor(firstEdge) - 1);
        int last = !resized && _last + 1 - lastEdge is >= .70 and <= 2.05
            ? _last : Math.Min(_count - 1, (int)Math.Ceiling(lastEdge));
        if (first == _first && last == _last) return;
        (_first, _last) = (first, last);
        foreach (int index in _items.Keys.ToArray())
        {
            var card = _items[index];
            if (index >= first && index <= last) continue;
            if (card.IsKeyboardFocusWithin || card.IsMouseCaptureWithin)
            {
                if (resized) Canvas.SetLeft(card, index * _stride);
                continue;
            }
            if (_displayedRow != null) TransformCard(card, false);
            _strip.Children.Remove(card);
            _items.Remove(index);
        }
        for (int index = first; index <= last; index++)
        {
            if (!_items.TryGetValue(index, out var card))
            {
                card = _create(index);
                card.UseLayoutRounding = true;
                card.IsTabStop = index == _anchor;
                AutomationProperties.SetPositionInSet(card, index + 1);
                AutomationProperties.SetSizeOfSet(card, _count);
                _items.Add(index, card);
                if (_displayedRow != null) TransformCard(card, true);
                _strip.Children.Add(card);
            }
            else if (!resized) continue;
            Canvas.SetLeft(card, index * _stride);
        }
    }

    // Tab moves between rows. Navigation within a season uses the arrow and paging keys,
    // so keyboard users can leave a thousand-episode row without traversing every card.
    private void UpdateTabStop()
    {
        int first = Math.Max(0, (int)Math.Ceiling((_view.HorizontalOffset - 1) / _stride));
        int last = Math.Min(_count - 1, (int)Math.Floor((_view.HorizontalOffset + _width + _gap + 1) / _stride) - 1);
        SetAnchor(Math.Clamp(_anchor, first, Math.Max(first, last)));
        if (IsKeyboardFocusWithin && !_motion.IsAnimating && Window.GetWindow(this)?.IsActive == true &&
            _items.TryGetValue(_anchor, out var target) && !target.IsKeyboardFocusWithin && Mouse.Captured == null)
            target.Focus();
    }

    private void SetAnchor(int index)
    {
        if (_anchor == index) return;
        if (_items.TryGetValue(_anchor, out var previous)) previous.IsTabStop = false;
        _anchor = index;
        if (_items.TryGetValue(index, out var next)) next.IsTabStop = true;
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        if (e.NewFocus is Button card && AutomationProperties.GetPositionInSet(card) is > 0 and var position)
            SetAnchor(position - 1);
    }

    private void UpdateArrows(bool? hovered = null)
    {
        bool visible = (hovered ?? IsMouseOver) || IsKeyboardFocusWithin;
        Set(_previous, _view.HorizontalOffset > 1);
        Set(_next, _view.HorizontalOffset < Limit - 1);
        if (_stride > 0 && (visible || _leftAction != null || _rightAction != null))
        {
            int first = (int)Math.Floor(_view.HorizontalOffset / _stride);
            double clipped = _view.HorizontalOffset - first * _stride;
            double left = _strip.Cell - clipped, right = clipped - _gap;
            TrackEdge(ref _leftAction, _previous, first, left);
            TrackEdge(ref _rightAction, _next, first + _columns, right);
            PositionAction(_leftAction, _previous.Width, left, 1);
            PositionAction(_rightAction, _next.Width, right, -1);
        }

        void Set(Button arrow, bool available)
        {
            if (arrow.IsEnabled != available) arrow.IsEnabled = available;
            var state = visible && available ? Visibility.Visible : Visibility.Hidden;
            if (arrow.Visibility != state) arrow.Visibility = state;
        }
    }

    private void TrackEdge(ref FrameworkElement? prior, Button arrow, int index, double visible)
    {
        var action = arrow.Visibility == Visibility.Visible && visible > 0 && visible < _strip.Cell - .01 &&
            _items.TryGetValue(index, out var card) ? card.GetValue(CenterActionProperty) as FrameworkElement : null;
        if (prior != action && prior != null)
        {
            prior.Visibility = Visibility.Visible;
            if (prior.RenderTransform is TranslateTransform offset) offset.X = 0;
        }
        prior = action;
    }

    // A touchpad can leave half a card beneath a paging arrow. Move the entire
    // play button with its glyph, and retire it if even the full hit area won't
    // fit. Keep the paging controls stationary throughout a continuous gesture.
    private void PositionAction(FrameworkElement? action, double arrowWidth, double visible, int direction)
    {
        const double gap = 3;
        if (action == null) return;
        var state = visible >= arrowWidth + action.Width + gap * 2 ? Visibility.Visible : Visibility.Hidden;
        if (action.Visibility != state) action.Visibility = state;
        if (state == Visibility.Hidden) return;
        double shift = Math.Max(0, arrowWidth + gap + (action.Width + _strip.Cell) * .5 - visible);
        if (action.RenderTransform is TranslateTransform current) current.X = direction * shift;
        else if (shift > 0) action.RenderTransform = new TranslateTransform(direction * shift, 0);
    }

    public void Step(int direction) => Move(Target + Math.Sign(direction) * _columns * _stride);

    public void Center(int index)
    {
        if (_stride <= 0) return;
        SetAnchor(Math.Clamp(index, 0, _count - 1));
        double target = Math.Clamp((_anchor - (_columns - 1) / 2) * _stride, 0, Limit);
        if (Math.Abs(target - _view.HorizontalOffset) <= _width) Move(target);
        else Jump(target);
    }

    // WPF has a routed event for vertical wheel input only. Native horizontal wheel and
    // precision touchpad messages go to just the hovered row and never to cached pages.
    private void AttachWheel()
    {
        if (_source != null || PresentationSource.FromVisual(this) is not HwndSource source) return;
        _source = source;
        source.AddHook(WheelHook);
    }

    private void DetachWheel()
    {
        if (_source is { IsDisposed: false }) _source.RemoveHook(WheelHook);
        _source = null;
    }

    private nint WheelHook(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int wmMouseHWheel = 0x020E;
        if (message == wmMouseHWheel && IsEnabled && IsMouseOver)
            handled = WheelBy(unchecked((short)(wParam >> 16)));
        return 0;
    }

    internal bool WheelBy(int delta, bool routed = false)
    {
        if (!_motion.WheelBy(delta, _stride, Limit)) return false;
        // WM_MOUSEHWHEEL bypasses the window's routed preview handler. An accepted
        // swipe should keep the visible shelf even if a progress refresh is in flight.
        if (!routed && IsLoaded && Window.GetWindow(this) is MainWindow host) host.ClaimVisiblePage();
        return true;
    }

    protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
    {
        base.OnPreviewMouseWheel(e);
        if (e.Handled || _stride == 0 || (!_wheel && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))) return;
        if (WheelBy(-e.Delta, routed: true)) e.Handled = true;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled || _stride == 0 || Keyboard.Modifiers != ModifierKeys.None) return;
        var current = _items.FirstOrDefault(entry => entry.Value.IsKeyboardFocusWithin);
        int index = current.Value != null ? current.Key : (int)Math.Round(Target / _stride);
        int next = e.Key switch
        {
            Key.Left => index - 1,
            Key.Right => index + 1,
            Key.PageUp => index - _columns,
            Key.PageDown => index + _columns,
            Key.Home => 0,
            Key.End => _count - 1,
            _ => -1
        };
        if (next < 0 && e.Key is not (Key.Left or Key.PageUp)) return;
        e.Handled = true;
        next = Math.Clamp(next, 0, _count - 1);
        double start = Math.Clamp(Target, (next + 1 - _columns) * _stride, next * _stride);
        SetAnchor(next);
        Jump(start);
        if (IsKeyboardFocusWithin) _items[next].Focus();
    }

    private void Jump(double offset)
    {
        Realize(offset);
        _motion.Jump(offset);
    }

    private void Move(double offset)
    {
        offset = Math.Clamp(offset, 0, Limit);
        if (Math.Abs(offset - Target) < .5) return;
        _motion.MoveTo(offset);
    }
}
