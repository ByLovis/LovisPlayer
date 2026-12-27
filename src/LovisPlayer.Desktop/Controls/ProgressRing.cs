namespace LovisPlayer.Desktop.Controls;

/// <summary>One arc represents both indeterminate loading and progress towards
/// resuming a stalled stream. No layout or animation work when collapsed.</summary>
public sealed class ProgressRing : FrameworkElement
{
    private readonly RotateTransform _rotation = new();
    private readonly LoopingRotation _spin = new();
    private bool _waiting = true;
    private double _value;

    public bool IsIndeterminate
    {
        get => _waiting;
        set
        {
            if (_waiting == value) return;
            _waiting = value;
            UpdateAnimation();
            InvalidateVisual();
        }
    }

    public double Value
    {
        get => _value;
        set
        {
            value = double.IsFinite(value) ? Math.Clamp(value, 0, 100) : 0;
            if (_value == value) return;
            _value = value;
            if (!_waiting) InvalidateVisual();
        }
    }

    public ProgressRing()
    {
        IsHitTestVisible = false;
        RenderTransformOrigin = new(.5, .5);
        RenderTransform = _rotation;
        IsVisibleChanged += (_, _) => UpdateAnimation();
    }

    private void UpdateAnimation()
    {
        bool animate = _waiting && IsVisible && SystemParameters.ClientAreaAnimation;
        if (animate) _spin.Start(_rotation, TimeSpan.FromMilliseconds(925));
        else _spin.Stop(_rotation);
    }

    protected override void OnRender(DrawingContext dc)
    {
        const double stroke = 2.4;
        double radius = (Math.Min(ActualWidth, ActualHeight) - stroke) / 2;
        if (radius <= 0) return;
        Point center = new(ActualWidth / 2, ActualHeight / 2);
        dc.DrawEllipse(null, new(ColorOf("#35FFFFFF"), stroke), center, radius, radius);
        double part = _waiting ? .31 : _value / 100;
        if (part <= 0) return;
        var pen = new Pen(ColorOf("AccentLight"), stroke) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        if (part >= 1) { dc.DrawEllipse(null, pen, center, radius, radius); return; }
        var shape = new StreamGeometry();
        using (var path = shape.Open())
        {
            path.BeginFigure(new(center.X, center.Y - radius), false, false);
            double angle = part * Math.Tau;
            path.ArcTo(new(center.X + radius * Math.Sin(angle), center.Y - radius * Math.Cos(angle)),
                new(radius, radius), 0, part > .5, SweepDirection.Clockwise, true, false);
        }
        shape.Freeze();
        dc.DrawGeometry(null, pen, shape);
    }
}
