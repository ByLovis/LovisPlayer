namespace LovisPlayer.Desktop.Controls;

/// <summary>A scene contains library visuals only. The cover is a fixed canvas with
/// moving images, so all lenses see the same pan and blend at composition time.</summary>
internal sealed class GlassScene(MainWindow window)
{
    private readonly HashSet<LiquidGlass> _lenses = [];
    private BackdropSurface? _surface;
    private DispatcherOperation? _pending;
    private Border? _header;

    // The title-bar groups share a narrow, softened pass of the viewport
    // instead of asking WPF to re-render the whole page separately for each group.
    // Only the underlay is reduced. Glyphs and the lens shader stay at full DPI.
    private Border Header()
    {
        var size = new Size(window.Scroller.ActualWidth, window.ChromeHeader.ActualHeight);
        _header ??= new Border
        {
            CacheMode = new BitmapCache(.75),
            Background = new VisualBrush(window.Scroller)
            {
                AutoLayoutContent = false,
                Stretch = Stretch.Fill,
                ViewboxUnits = BrushMappingMode.Absolute
            }
        };
        if (_header.RenderSize != size)
        {
            ((VisualBrush)_header.Background).Viewbox = new Rect(size);
            _header.Measure(size);
            _header.Arrange(new Rect(size));
        }
        return _header;
    }

    internal void Connect(LiquidGlass lens)
    {
        _lenses.Add(lens);
        Refresh();
    }

    internal void Disconnect(LiquidGlass lens)
    {
        _lenses.Remove(lens);
        if (_lenses.Count == 0) _header = null;
    }

    internal void Mount(BackdropSurface surface)
    {
        _surface = surface;
        Refresh();
    }

    internal void Unmount(BackdropSurface surface)
    {
        if (_surface != surface) return;
        _surface = null;
        _header = null;
        foreach (var lens in _lenses) lens.ClearArt();
    }

    internal void Refresh()
    {
        if (_pending != null || window.Dispatcher.HasShutdownStarted) return;
        _pending = window.Dispatcher.InvokeAsync(() =>
        {
            _pending = null;
            Project();
        }, DispatcherPriority.Loaded);
    }

    // ScrollChanged fires after arrangement. Read coordinates now, before composition,
    // so a fast wheel gesture can't show the previous crop for a frame.
    internal void Scroll()
    {
        if (_surface != null) Project();
    }

    private void Project()
    {
        var surface = _surface;
        if (surface == null || !window.IsVisible || !surface.IsVisible ||
            !window.IsAncestorOf(surface) || surface.ActualWidth < 1 || surface.ActualHeight < 1)
        {
            _header = null;
            foreach (var lens in _lenses) lens.ClearArt();
            return;
        }

        var bounds = new Rect(surface.TranslatePoint(default, window), surface.RenderSize);
        foreach (var lens in _lenses)
        {
            if (!lens.IsVisible || !window.IsAncestorOf(lens) || lens.ActualWidth <= 1 || lens.ActualHeight <= 1)
            {
                lens.ClearArt();
                continue;
            }
            // Top controls are siblings of the viewport. Source their crop from
            // the actual scrolled content, including a title passing behind them.
            // Lenses inside the page can only sample the isolated artwork plane.
            if (window.ChromeHeader.IsAncestorOf(lens))
            {
                var slot = new Rect(lens.TranslatePoint(default, window.Scroller), lens.RenderSize);
                lens.Project(Header(), slot, 2, chrome: true);
                continue;
            }

            var rect = new Rect(lens.TranslatePoint(default, window), lens.RenderSize);
            if (!bounds.IntersectsWith(rect))
            {
                lens.ClearArt();
                continue;
            }
            var crop = new Rect(rect.X - bounds.X, rect.Y - bounds.Y, rect.Width, rect.Height);
            // All in-page lenses see both gradients, including the cinema fade
            // under the pager. The surface contains no labels or controls.
            lens.Project(surface, crop, (bounds.Bottom - rect.Top) / rect.Height, chrome: false);
        }
    }
}
