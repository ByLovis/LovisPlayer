using System.Windows.Media.Animation;

namespace LovisPlayer.Desktop.Controls;

public enum GlassKind { Control, Navigation, Selection, Primary, Subtle, Transport, Drawer, Panel, Inset, Badge, QuickPlay }

/// <summary>Decorates an ordinary WPF layout without changing its input bounds. Refraction
/// is restricted to the library behind the pane. Its own content remains sharp.</summary>
public sealed class LiquidGlass : Grid
{
    public static readonly DependencyProperty AppearanceProperty = DependencyProperty.RegisterAttached(
        "Appearance", typeof(GlassAppearance), typeof(LiquidGlass),
        new FrameworkPropertyMetadata(GlassAppearance.Automatic, FrameworkPropertyMetadataOptions.Inherits, Changed));
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(nameof(Kind),
        typeof(GlassKind), typeof(LiquidGlass), new FrameworkPropertyMetadata(GlassKind.Control, Changed));
    public static readonly DependencyProperty RadiusProperty = DependencyProperty.Register(nameof(Radius),
        typeof(double), typeof(LiquidGlass), new FrameworkPropertyMetadata(Corners.Control, Changed));

    public static void SetAppearance(DependencyObject target, GlassAppearance value) => target.SetValue(AppearanceProperty, value);
    public static GlassAppearance GetAppearance(DependencyObject target) => (GlassAppearance)target.GetValue(AppearanceProperty);

    public double Radius { get => (double)GetValue(RadiusProperty); set => SetValue(RadiusProperty, value); }
    public GlassKind Kind { get => (GlassKind)GetValue(KindProperty); set => SetValue(KindProperty, value); }

    internal static readonly DependencyProperty RevisionProperty = DependencyProperty.RegisterAttached(
        "Revision", typeof(int), typeof(LiquidGlass),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.Inherits, Changed));

    private static bool HasHardwareGlass => (RenderCapability.Tier >> 16) >= 2 &&
        RenderCapability.IsPixelShaderVersionSupported(2, 0) && !SystemParameters.IsRemoteSession;

    internal static bool CanIlluminate(DependencyObject target) =>
        GetAppearance(target) == GlassAppearance.Automatic && !SystemParameters.HighContrast &&
        SystemParameters.ClientAreaAnimation && HasHardwareGlass;

    internal static void Configure(Window window, GlassAppearance mode)
    {
        SetAppearance(window, mode);
        window.SourceInitialized += (_, _) =>
        {
            SystemParameters.StaticPropertyChanged += SystemChanged;
            RenderCapability.TierChanged += TierChanged;
        };
        window.Closed += (_, _) =>
        {
            SystemParameters.StaticPropertyChanged -= SystemChanged;
            RenderCapability.TierChanged -= TierChanged;
        };

        void SystemChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName is nameof(SystemParameters.HighContrast) or nameof(SystemParameters.ClientAreaAnimation)
                or nameof(SystemParameters.IsRemoteSession) or null or "") Renew();
        }

        void TierChanged(object? sender, EventArgs args) => Renew();

        void Renew()
        {
            if (window.Dispatcher.HasShutdownStarted) return;
            if (!window.Dispatcher.CheckAccess()) { window.Dispatcher.InvokeAsync(Renew); return; }
            window.SetValue(RevisionProperty, (int)window.GetValue(RevisionProperty) + 1);
        }
    }

    private readonly Grid _material = new() { IsHitTestVisible = false, RenderTransformOrigin = new(.5, .5) };
    private readonly GlassFinish _finish = new();
    private readonly Border _light = new() { Opacity = 0 };
    private readonly Border _plate = new() { Visibility = Visibility.Collapsed };
    private readonly ScaleTransform _scale = new();
    private GlassScene? _scene;
    private UIElement? _pointer;
    private PointerLight? _pageLight;
    private bool _lit;
    private VisualBrush? _brush;
    private RadialGradientBrush? _shine, _glint;
    private LinearGradientBrush? _fade;
    private Size _shape;
    private double _bevel;
    private GlassAppearance _mode;
    private bool _pressed;
    private bool _hover;
    private DispatcherOperation? _move;
    private Point _location;
    private bool IsLarge => Kind is GlassKind.Navigation or GlassKind.Transport or GlassKind.Drawer or GlassKind.Panel or GlassKind.Inset || ActualWidth > 320;
    internal bool IsConnected => _pointer != null;
    internal bool IsRefracting => _plate.Effect is LensEffect && _plate.Visibility == Visibility.Visible;

    public LiquidGlass()
    {
        Background = Brushes.Transparent;
        _material.RenderTransform = _scale;
        _material.Children.Add(_plate);
        _material.Children.Add(_finish);
        _material.Children.Add(_light);
        Children.Add(_material);
        Loaded += (_, _) => Connect();
        Unloaded += (_, _) => Disconnect();
        IsVisibleChanged += (_, _) =>
        {
            if (IsLoaded && IsVisible) Connect();
            else Disconnect();
        };
        SizeChanged += (_, _) => Reshape();
    }

    private static void Changed(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not LiquidGlass lens || !lens.IsLoaded) return;
        lens.Disconnect();
        lens.Connect();
    }

    private void Connect()
    {
        if (_pointer != null || !IsVisible) return;
        _mode = SystemParameters.HighContrast ? GlassAppearance.Opaque : GetAppearance(this);
        if (_mode == GlassAppearance.Automatic && !HasHardwareGlass)
            _mode = GlassAppearance.Lightweight;
        _pointer = TemplatedParent as Control ?? (UIElement)this;
        if (_mode == GlassAppearance.Automatic)
        {
            var window = Window.GetWindow(this);
            if (window is MainWindow host && host.IsAncestorOf(this) && Kind is GlassKind.Control or GlassKind.Navigation or GlassKind.Primary or GlassKind.Selection)
            {
                _scene = host.Optics;
                _scene.Connect(this);
            }
            if (SystemParameters.ClientAreaAnimation)
            {
                _pageLight = window switch
                {
                    MainWindow library when library.IsAncestorOf(this) => library.PageLight,
                    Sheet sheet when sheet.IsAncestorOf(this) => sheet.PageLight,
                    PlayerOverlay hud when hud.IsAncestorOf(this) => hud.PanelLight,
                    _ => null
                };
                if (_pageLight != null) _pageLight.Connect(this);
                else
                {
                    _pointer.MouseMove += Track;
                    _pointer.MouseLeave += Leave;
                }
                if (!IsLarge && _pointer is not System.Windows.Controls.Primitives.ToggleButton)
                {
                    _pointer.PreviewMouseLeftButtonDown += Press;
                    _pointer.PreviewMouseLeftButtonUp += Release;
                    _pointer.LostMouseCapture += Release;
                }
            }
        }
        Reshape();
    }

    private void Disconnect()
    {
        if (_pointer == null) return;
        _pageLight?.Disconnect(this);
        _pageLight = null;
        _pointer.MouseMove -= Track;
        _pointer.MouseLeave -= Leave;
        _pointer.PreviewMouseLeftButtonDown -= Press;
        _pointer.PreviewMouseLeftButtonUp -= Release;
        _pointer.LostMouseCapture -= Release;
        _pointer = null;
        _move?.Abort();
        _move = null;
        _scene?.Disconnect(this);
        _scene = null;
        _lit = _hover = _pressed = false;
        _light.BeginAnimation(OpacityProperty, null);
        _light.Opacity = 0;
        _scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _scale.ScaleX = _scale.ScaleY = 1;
        ClearArt();
    }

    private void Reshape()
    {
        if (RenderSize.Width < 1 || RenderSize.Height < 1) return;
        double radius = Math.Clamp(Radius, 0, Math.Min(RenderSize.Width, RenderSize.Height) * .5);
        _material.Clip = new RectangleGeometry(new Rect(RenderSize), radius, radius);
        _light.CornerRadius = new CornerRadius(radius);
        _finish.Kind = Kind;
        _finish.Radius = radius;
        _finish.Appearance = _mode;
        _finish.InvalidateVisual();
        _scene?.Refresh();
        InvalidateVisual();
    }

    // Only library visuals outside this lens are eligible sources. The brush and
    // the page share a compositor scene, including the cover's current crossfade.
    internal void Project(FrameworkElement visual, Rect crop, double coverage, bool chrome)
    {
        if (_scene == null || _mode != GlassAppearance.Automatic) return;
        if (_brush == null)
        {
            _brush = new VisualBrush
            {
                AutoLayoutContent = false,
                Stretch = Stretch.Fill,
                ViewboxUnits = BrushMappingMode.Absolute
            };
            _plate.Background = _brush;
            _plate.Effect = new LensEffect();
            _plate.Opacity = Kind switch
            {
                GlassKind.Primary => .38,
                GlassKind.Navigation => .67,
                GlassKind.Selection => .18,
                _ => chrome ? .98 : .81
            };
            _plate.Visibility = Visibility.Visible;
        }
        if (_brush.Visual != visual) _brush.Visual = visual;
        crop.Inflate(LensEffect.Overscan, LensEffect.Overscan);
        if (_brush.Viewbox != crop) _brush.Viewbox = crop;
        if (_shape != RenderSize || Math.Abs(_bevel - _finish.Radius) > .01)
        {
            _shape = RenderSize;
            _bevel = _finish.Radius;
            var effect = (LensEffect)_plate.Effect;
            effect.Shape(_shape, _bevel, IsLarge || chrome);
            if (_lit) effect.Illuminate(_location.X / _shape.Width, _location.Y / _shape.Height);
        }
        if (coverage >= 1.12)
        {
            _plate.OpacityMask = null;
            return;
        }
        _fade ??= new LinearGradientBrush(Colors.White, Colors.Transparent, new Point(), new Point(0, 1));
        _fade.GradientStops[0].Offset = Math.Max(0, coverage - .18);
        _fade.GradientStops[1].Offset = Math.Max(0, coverage);
        _plate.OpacityMask = _fade;
    }

    internal void ClearArt()
    {
        if (_brush == null) return;
        _plate.Visibility = Visibility.Collapsed;
        _plate.Effect = null;
        _plate.Background = _plate.OpacityMask = null;
        _brush.Visual = null;
        _brush = null;
        _fade = null;
        _shape = default;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (RenderSize.Width < 1 || RenderSize.Height < 1 || _mode == GlassAppearance.Opaque) return;
        var size = RenderSize;
        double r = Math.Clamp(Radius, 0, Math.Min(size.Width, size.Height) * .5);
        if (Kind is not (GlassKind.Selection or GlassKind.Subtle or GlassKind.Panel or GlassKind.Inset))
            dc.DrawRoundedRectangle(ColorOf("#14000000"), null, new Rect(0, 3, size.Width, size.Height), r, r);
    }

    private void Track(object sender, MouseEventArgs args) => MoveLight(args.GetPosition(this));

    internal void MoveLight(Point point)
    {
        if (_pointer == null || _mode != GlassAppearance.Automatic || !SystemParameters.ClientAreaAnimation) return;
        _location = point;
        _move ??= Dispatcher.InvokeAsync(ApplyLight, DispatcherPriority.Background);
    }

    private void ApplyLight()
    {
        _move = null;
        Illuminate(_location, over: true);
    }

    internal void Reflect(Point point)
    {
        double dx = Math.Max(-point.X, point.X - ActualWidth);
        double dy = Math.Max(-point.Y, point.Y - ActualHeight);
        // Cull just outside the radial brushes and shader glint. A tighter
        // transport limit lets neighbours share light across a gap while
        // keeping movement over the timeline away from the button row.
        bool transport = Kind == GlassKind.Transport;
        if (dx >= (transport ? 18.5 : IsLarge ? 63 : 39.5) || dy >= (transport ? 6 : IsLarge ? 41 : 29) ||
            !double.IsFinite(dx) || !double.IsFinite(dy))
        {
            Dim();
            return;
        }
        _location = point;
        Illuminate(point, dx <= 0 && dy <= 0 && _pointer?.IsMouseOver == true);
    }

    private void Illuminate(Point point, bool over)
    {
        if (_shine == null)
        {
            _shine = new RadialGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                RadiusX = IsLarge ? 62 : 36,
                RadiusY = IsLarge ? 37.5 : 21
            };
            _shine.GradientStops.Add(new(Color.FromArgb(IsLarge ? (byte)18 : (byte)30, 255, 255, 255), 0));
            _shine.GradientStops.Add(new(Color.FromArgb(0, 255, 255, 255), 1));
            _light.Background = _shine;
            _glint = new RadialGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                RadiusX = IsLarge ? 54 : 27,
                RadiusY = IsLarge ? 40.5 : 20
            };
            _glint.GradientStops.Add(new(Color.FromArgb(121, 255, 255, 255), 0));
            _glint.GradientStops.Add(new(Color.FromArgb(23, 255, 255, 255), .72));
            _glint.GradientStops.Add(new(Color.FromArgb(0, 255, 255, 255), 1));
            _light.BorderBrush = _glint;
            _light.BorderThickness = new(Math.Max(.5, 1 / VisualTreeHelper.GetDpi(this).DpiScaleX));
        }
        if (_hover != over)
        {
            _hover = over;
            if (!IsLarge && !_pressed) Deform(over ? 1.012 : 1, over ? 1.036 : 1, over ? 175 : 230);
        }
        if (!_lit)
        {
            _lit = true;
            Animate(_light, OpacityProperty, 1, 125);
        }
        else if ((_shine.Center - point).LengthSquared < .25) return;
        _shine.Center = _shine.GradientOrigin = point;
        _glint!.Center = _glint.GradientOrigin = point;
        if (_plate.Effect is LensEffect lens && ActualWidth > 0 && ActualHeight > 0)
            lens.Illuminate(point.X / ActualWidth, point.Y / ActualHeight);
    }

    private void Leave(object sender, MouseEventArgs args) => Dim();

    internal void Dim(bool immediate = false)
    {
        _move?.Abort();
        _move = null;
        if (!_lit && !_hover && !_pressed && !immediate) return;
        bool reset = _hover || _pressed;
        _lit = _hover = _pressed = false;
        if (_plate.Effect is LensEffect lens) lens.Dim();
        if (immediate)
        {
            _light.BeginAnimation(OpacityProperty, null);
            _light.Opacity = 0;
            _scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            _scale.ScaleX = _scale.ScaleY = 1;
            return;
        }
        Animate(_light, OpacityProperty, 0, 230);
        if (reset && !IsLarge) Deform(1, 1, 230);
    }

    private void Press(object sender, MouseButtonEventArgs args)
    {
        _pressed = true;
        Deform(.974, .932, 85);
    }

    private void Release(object sender, MouseEventArgs args)
    {
        if (!_pressed) return;
        _pressed = false;
        Deform(_hover ? 1.012 : 1, _hover ? 1.036 : 1, 305, spring: true);
    }

    private void Deform(double x, double y, int ms, bool spring = false)
    {
        Animate(_scale, ScaleTransform.ScaleXProperty, x, ms, spring);
        Animate(_scale, ScaleTransform.ScaleYProperty, y, ms, spring);
    }

    private static void Animate(DependencyObject target, DependencyProperty property, double value, int ms, bool spring = false)
    {
        double start = (double)target.GetValue(property);
        target.SetValue(property, value);
        var animation = new DoubleAnimation(start, value, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = spring ? new BackEase { Amplitude = 1.15, EasingMode = EasingMode.EaseOut }
                : new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        ((IAnimatable)target).BeginAnimation(property, animation);
    }
}
