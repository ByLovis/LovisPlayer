namespace LovisPlayer.Desktop.Controls;

/// <summary>Shared palette for panes and for lightweight surfaces such as badges.
/// Only a nearby pointer or actual contrast in the artwork defines a bright edge.</summary>
internal sealed class GlassFinish : FrameworkElement
{
    internal GlassKind Kind { get; set; }
    internal double Radius { get; set; }
    internal GlassAppearance Appearance { get; set; }

    private static Brush Gradient(params (string Color, double Offset)[] stops)
    {
        var brush = new LinearGradientBrush { StartPoint = new(.5, 0), EndPoint = new(.5, 1) };
        foreach (var (color, offset) in stops)
            brush.GradientStops.Add(new GradientStop(((SolidColorBrush)ColorOf(color)).Color, offset));
        brush.Freeze();
        return brush;
    }

    // Keep the neutral lift small over darkened covers. The tint's opacity
    // still protects white labels where a bright scene fills the entire pane.
    private static readonly Brush Transmission = Gradient(("#6C424346", 0), ("#7825282B", 1));
    // A neutral lift over the shaded poster keeps the silhouette visible on
    // snow and on night scenes, including the seam at the end of the cover.
    private static readonly Brush Rail = Gradient(("#11FFFFFF", 0), ("#0BFFFFFF", 1));
    private static readonly Brush Active = Gradient(("#26FFFFFF", 0), ("#1BFFFFFF", 1));
    private static readonly Brush Pearl = Gradient(("#FCFFFFFF", 0), ("#EDFFFFFF", 1));
    private static readonly Brush QuickPlay = Gradient(("#9EFFFFFF", 0), ("#78FFFFFF", 1));
    // Keep a dark backing wherever the video can be bright.
    private static readonly Brush ClearHud = Gradient(("#80333538", 0), ("#89181A1D", 1));
    private static readonly Brush ClearDrawer = Gradient(("#B6202225", 0), ("#C4141619", 1));
    private static readonly Brush Hud = Gradient(("#A3474749", 0), ("#A8313133", .62), ("#AB2D2D2F", 1));
    private static readonly Brush Drawer = Gradient(("#DC343436", 0), ("#E0262628", 1));
    private static readonly Brush Quiet = Gradient(("#15FFFFFF", 0), ("#0EFFFFFF", 1));
    private static readonly Brush Panel = Gradient(("#11FFFFFF", 0), ("#0CFFFFFF", 1));
    private static readonly Brush Inset = Gradient(("#1AFFFFFF", 0), ("#12FFFFFF", 1));
    private static readonly Brush Badge = Gradient(("#B7353538", 0), ("#BE1D1D20", 1));

    internal static Brush Surface(GlassKind kind, GlassAppearance appearance)
    {
        if (appearance == GlassAppearance.Opaque || SystemParameters.HighContrast)
            return ColorOf(kind switch
            {
                GlassKind.Primary or GlassKind.QuickPlay => "#F7F7F8",
                GlassKind.Selection or GlassKind.Inset => "#3A3A3C",
                GlassKind.Navigation => "#1C1C1E",
                GlassKind.Drawer or GlassKind.Badge => "#212123",
                GlassKind.Panel or GlassKind.Subtle => "#252527",
                _ => "#303032"
            });
        if (appearance == GlassAppearance.Lightweight && kind is GlassKind.Navigation or GlassKind.Control)
            return kind == GlassKind.Navigation ? ColorOf("#D01E1E20") : ColorOf("#C02D2E30");
        return kind switch
        {
            GlassKind.Navigation => Rail,
            GlassKind.Primary => Pearl,
            GlassKind.QuickPlay => QuickPlay,
            GlassKind.Selection => Active,
            GlassKind.Transport => appearance == GlassAppearance.Automatic ? ClearHud : Hud,
            GlassKind.Drawer => appearance == GlassAppearance.Automatic ? ClearDrawer : Drawer,
            GlassKind.Subtle => Quiet,
            GlassKind.Panel => Panel,
            GlassKind.Inset => Inset,
            GlassKind.Badge => Badge,
            _ => Transmission
        };
    }

    protected override void OnRender(DrawingContext dc)
    {
        var size = RenderSize;
        if (size.Width < 2 || size.Height < 2) return;
        double r = Math.Clamp(Radius, 0, Math.Min(size.Width, size.Height) * .5);
        dc.DrawRoundedRectangle(Surface(Kind, Appearance),
            SystemParameters.HighContrast ? new Pen(SystemColors.WindowTextBrush, 1) : null,
            new Rect(size), r, r);
    }
}

/// <summary>Passive, solid-layout material. Hundreds of labels can share one
/// frozen brush. No individual shaders, pointer handlers or animation clocks.</summary>
public sealed class GlassBorder : Border
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(nameof(Kind),
        typeof(GlassKind), typeof(GlassBorder), new FrameworkPropertyMetadata(GlassKind.Panel));

    public GlassKind Kind { get => (GlassKind)GetValue(KindProperty); set => SetValue(KindProperty, value); }

    public GlassBorder() => Repaint();

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == KindProperty || e.Property == LiquidGlass.AppearanceProperty ||
            e.Property == LiquidGlass.RevisionProperty) Repaint();
    }

    private void Repaint() => Background = GlassFinish.Surface(Kind, LiquidGlass.GetAppearance(this));
}
