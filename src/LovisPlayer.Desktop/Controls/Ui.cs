using System.Windows.Automation;
using System.Windows.Media.Animation;

namespace LovisPlayer.Desktop.Controls;

internal static class Glyph
{
    public const string Home = "\uE80F", Heart = "\uEB51", HeartFill = "\uEB52", Clock = "\uE81C",
        Folder = "\uE8B7", Movie = "\uE8B2", Series = "\uE7F4", Video = "\uE714", Album = "\uE8F1",
        Play = "\uE768", PlaySolid = "\uF5B0", Pause = "\uE769", Add = "\uE710", Minus = "\uE738",
        Close = "\uE711", Back = "\uE72B", Forward = "\uE72A", Left = "\uE76B", Right = "\uE76C",
        Up = "\uE70E", Down = "\uE70D", Link = "\uE71B", Library = "\uE8A9", Browse = "\uE838",
        Sources = "\uE8F1", Grid = "\uE80A", List = "\uE8FD", Monitor = "\uE7F4", Display = "\uE7F8",
        Search = "\uE721", Settings = "\uE713", User = "\uE77B", Cloud = "\uE753", Photo = "\uE91B",
        Internet = "\uE774", Check = "\uE73E", CheckCircle = "\uE930", Remove = "\uE74D",
        Refresh = "\uE72C", More = "\uE712", Edit = "\uE70F", Info = "\uE946", Filter = "\uE71C",
        Star = "\uE735", History = "\uE81C", Disk = "\uEDA2", Headphones = "\uE7F6", Sound = "\uE995",
        Volume = "\uE767", Mute = "\uE74F", Full = "\uE740", Restore = "\uE73F", Pip = "\uEE40",
        Top = "\uE718", Subtitle = "\uE7F0", Chat = "\uE90A", Queue = "\uE90B", Speed = "\uEC4A",
        Previous = "\uE892", Next = "\uE893", Undo = "\uE7A7", Redo = "\uE7A6", Chapters = "\uE8EF",
        Lock = "\uE72E", Wifi = "\uE701", Keyboard = "\uE765", Save = "\uE74E", Help = "\uE897",
        Pin = "\uE840", Open = "\uE8E5", Expand = "\uE700", Error = "\uEA39", Film = "\uE8B2";
}

internal static class Ui
{
    // Literal colors form a small fixed application palette. Brushes are immutable and
    // can be shared across cached page trees, even when new posters are realized.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Brush> Palette = new();

    public static Brush ColorOf(string name) => !name.StartsWith('#')
        ? (Brush)Application.Current.FindResource(name)
        : Palette.GetOrAdd(name, static color =>
        {
            var brush = (SolidColorBrush)new BrushConverter().ConvertFromInvariantString(color)!;
            brush.Freeze();
            return brush;
        });

    public static TextBlock Txt(string? value, double size = 14, string color = "Text", bool bold = false,
        bool wrap = false) => new()
        {
            Text = value ?? "",
            FontSize = size,
            Foreground = ColorOf(color),
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

    public static TextBlock Icon(string glyph, double size = 17, string? color = null)
    {
        var text = new TextBlock
        {
            Text = glyph,
            FontSize = size,
            FontFamily = (FontFamily)Application.Current.FindResource("Symbols"),
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            MinWidth = size
        };
        if (color != null) text.Foreground = ColorOf(color);
        return text;
    }

    public static StackPanel Row(params UIElement[] children)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var item in children) panel.Children.Add(item);
        return panel;
    }

    public static StackPanel Column(params UIElement[] children)
    {
        var panel = new StackPanel();
        foreach (var item in children) panel.Children.Add(item);
        return panel;
    }

    public static T Space<T>(this T element, double left = 0, double top = 0, double right = 0, double bottom = 0)
        where T : FrameworkElement
    {
        element.Margin = new(left, top, right, bottom);
        return element;
    }

    public static DockPanel Sides(UIElement left, UIElement right)
    {
        var dock = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(right, Dock.Right);
        dock.Children.Add(right);
        dock.Children.Add(left);
        return dock;
    }

    public static GlassBorder Card(UIElement child, GlassKind kind = GlassKind.Panel, double radius = Corners.Panel, double padding = 0) =>
        new() { Kind = kind, CornerRadius = new(radius), Padding = new(padding), Child = child };

    public static T Rounded<T>(this T panel, double radius = Corners.Panel) where T : FrameworkElement
    {
        panel.SizeChanged += (_, _) => panel.Clip = new RectangleGeometry(
            new Rect(0, 0, panel.ActualWidth, panel.ActualHeight), radius, radius);
        return panel;
    }

    public static Button Btn(string text, Action click, string style = "ButtonBase", string? icon = null)
    {
        var button = new Button { Style = (Style)Application.Current.FindResource(style) };
        button.Content = icon == null ? text : Row(Icon(icon, 16).Space(right: 8), new TextBlock
        {
            Text = text,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        button.Click += (_, _) => click();
        AutomationProperties.SetName(button, text);
        return button;
    }

    public static Button Symbol(string glyph, string label, Action click, double size = 16, bool standalone = false)
    {
        var button = Btn(glyph, click, standalone ? "GlassSymbol" : "Symbol");
        button.FontSize = size;
        button.ToolTip = label;
        AutomationProperties.SetName(button, label);
        return button;
    }

    // Icons sharing a toolbar get one continuous glass surface, with the
    // focused or selected command layered over it.
    public static LiquidGlass Toolbar(FrameworkElement commands, HorizontalAlignment align)
    {
        var bar = new LiquidGlass { Kind = GlassKind.Panel, Radius = Corners.Panel, HorizontalAlignment = align };
        bar.Children.Add(commands.Space(4, 4, 4, 4));
        return bar;
    }

    public static Button LinkTo(UIElement child, string label, Action click)
    {
        var button = Btn(label, click, "Flat");
        button.Content = child;
        return button;
    }

    public static GlassBorder Pill(string label, GlassKind kind = GlassKind.Badge, string color = "Text")
    {
        var badge = Card(Txt(label, 11.5, color, true), kind, Corners.Small);
        badge.Padding = new(8, 3, 8, 3);
        badge.HorizontalAlignment = HorizontalAlignment.Left;
        badge.VerticalAlignment = VerticalAlignment.Center;
        return badge;
    }

    public static Border Rule() => new() { Height = 1, Background = ColorOf("Line") };

    public static ComboBox Choices(IEnumerable<string> items, int index, Action<int> change, double width = double.NaN)
    {
        var combo = new ComboBox { ItemsSource = items.ToList(), Width = width, SelectedIndex = index, VerticalAlignment = VerticalAlignment.Center };
        combo.SelectionChanged += (_, _) => { if (combo.SelectedIndex >= 0) change(combo.SelectedIndex); };
        return combo;
    }

    public static CheckBox Switch(bool value, Action<bool> change, string? label = null)
    {
        var control = new CheckBox { IsChecked = value, Content = label, VerticalAlignment = VerticalAlignment.Center };
        // Automation peers call OnToggle directly, bypassing Click.
        control.Checked += (_, _) => Toggle(true);
        control.Unchecked += (_, _) => Toggle(false);

        void Toggle(bool enabled)
        {
            if (control.IsVisible && SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast &&
                LiquidGlass.GetAppearance(control) == GlassAppearance.Automatic &&
                control.Template?.FindName("Thumb", control) is FrameworkElement thumb)
            {
                var offset = new TranslateTransform();
                thumb.RenderTransform = offset;
                offset.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(enabled ? -19 : 19, 0,
                    TimeSpan.FromMilliseconds(220))
                {
                    EasingFunction = new BackEase { Amplitude = .8, EasingMode = EasingMode.EaseOut },
                    FillBehavior = FillBehavior.Stop
                });
            }
            change(enabled);
        }
        return control;
    }

    public static Slider RangeControl(double min, double max, double initial, double step, Action<double> change, double width = 150)
    {
        var control = new TransportSlider
        {
            Style = (Style)Application.Current.FindResource(typeof(Slider)),
            IsMoveToPointEnabled = false,
            Minimum = min,
            Maximum = max,
            Value = initial,
            TickFrequency = step,
            IsSnapToTickEnabled = true,
            Width = width,
            VerticalAlignment = VerticalAlignment.Center,
            SmallChange = step,
            LargeChange = 5 * step
        };
        control.ValueChanged += (_, _) => change(control.Value);
        return control;
    }

    public static void Fade(FrameworkElement element, double milliseconds = 180)
    {
        if (!SystemParameters.ClientAreaAnimation) return;
        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(milliseconds))
        {
            FillBehavior = FillBehavior.Stop,
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        });
    }

    public static TextBox Field(string value, string hint)
    {
        var field = new TextBox { Text = value, ToolTip = hint, MaxLength = 8192 };
        AutomationProperties.SetName(field, hint);
        return field;
    }

    public static UIElement Labeled(string label, FrameworkElement input, string? note = null)
    {
        var block = Column(Txt(label, 13, "Body", true).Space(bottom: 8), input);
        if (note != null) block.Children.Add(Txt(note, 12, "Muted", wrap: true).Space(top: 4));
        AutomationProperties.SetName(input, label);
        return block.Space(top: 16);
    }

    public static string Failure(Exception error) => error switch
    {
        Playback.MpvException mpv => mpv.Message,
        DllNotFoundException => "找不到播放内核。请确认 libmpv-2.dll 位于程序目录。",
        _ => ServiceException.Describe(error)
    };
}
