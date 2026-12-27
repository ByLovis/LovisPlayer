namespace LovisPlayer.Desktop.Controls;

/// <summary>Reflows equal-width tiles without rebuilding images or control trees on window resize.</summary>
internal sealed partial class TilePanel(double minWidth, double gap = 16, int maxColumns = 12, double rowGap = 20) : Panel
{
    private readonly List<double> _rowHeights = [];
    private int _columns = 1;

    protected override Size MeasureOverride(Size availableSize)
    {
        _rowHeights.Clear();
        double width = double.IsFinite(availableSize.Width) ? availableSize.Width : minWidth;
        _columns = Math.Clamp((int)((width + gap) / (minWidth + gap)), 1, maxColumns);
        double cell = Math.Max(0, (width - (_columns - 1) * gap) / _columns);
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            UIElement item = InternalChildren[i];
            if (i % _columns == 0) _rowHeights.Add(0);
            item.Measure(new Size(cell, double.PositiveInfinity));
            _rowHeights[^1] = Math.Max(_rowHeights[^1], item.DesiredSize.Height);
        }
        return new Size(width, _rowHeights.Sum() + Math.Max(0, _rowHeights.Count - 1) * rowGap);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double cell = Math.Max(0, (finalSize.Width - (_columns - 1) * gap) / _columns);
        double top = 0;
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            int row = i / _columns;
            InternalChildren[i].Arrange(new Rect((i % _columns) * (cell + gap), top, cell, _rowHeights[row]));
            if (i % _columns == _columns - 1) top += _rowHeights[row] + rowGap;
        }
        return finalSize;
    }
}

internal sealed class RatioBox(double aspect) : Decorator
{
    protected override Size MeasureOverride(Size constraint)
    {
        double width = double.IsFinite(constraint.Width) ? constraint.Width : 180;
        var size = new Size(width, width / aspect);
        Child?.Measure(size);
        return size;
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        Child?.Arrange(new Rect(arrangeSize));
        return arrangeSize;
    }
}

// The scene references this single, stationary visual. A carousel can temporarily
// contain two covers without replacing the brushes that refract their composite.
internal sealed class BackdropSurface : Grid
{
    private GlassScene? _scene;
    // The carousel animates only this image layer. GlassScene samples its
    // parent so the same scrims reach the page and every refracted edge.
    internal Grid Covers { get; } = new() { Background = ColorOf("Canvas") };

    public BackdropSurface()
    {
        ClipToBounds = true;
        Children.Add(Covers);
        IsHitTestVisible = false;
        Loaded += (_, _) =>
        {
            _scene = (Window.GetWindow(this) as MainWindow)?.Optics;
            _scene?.Mount(this);
        };
        Unloaded += (_, _) => { _scene?.Unmount(this); _scene = null; };
        SizeChanged += (_, _) => _scene?.Refresh();
    }
}

// The header is measured from the text and actions. The picture fills it even after plot expansion.
internal sealed class BackdropImage : Image
{
    public BackdropImage()
    {
        Stretch = Stretch.UniformToFill;
        ClipToBounds = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
    }

    protected override Size MeasureOverride(Size constraint) => new();
    protected override Size ArrangeOverride(Size arrangeBounds) => arrangeBounds;
    protected override void OnRender(DrawingContext context)
    {
        if (Source is not { Width: > 0, Height: > 0 } bitmap) return;
        var bounds = Fit(bitmap, RenderSize);
        context.DrawImage(bitmap, bounds);
    }

    internal static Rect Fit(ImageSource source, Size size)
    {
        double ratio = Math.Max(size.Width / source.Width, size.Height / source.Height);
        double width = source.Width * ratio, height = source.Height * ratio;
        return new((size.Width - width) / 2, (size.Height - height) / 2, width, height);
    }
}

internal sealed class HeroBox : Decorator
{
    internal double Rail
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            InvalidateMeasure();
        }
    }

    protected override Size MeasureOverride(Size constraint)
    {
        double width = double.IsFinite(constraint.Width) ? constraint.Width : 960;
        var size = new Size(width, Math.Clamp((width - Rail * .72) / 2.35, 382, 625));
        Child?.Measure(size);
        return size;
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        Child?.Arrange(new Rect(arrangeSize));
        return arrangeSize;
    }
}
