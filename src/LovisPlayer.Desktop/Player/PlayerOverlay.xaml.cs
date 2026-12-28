using System.Windows.Media.Animation;

namespace LovisPlayer.Desktop;

internal partial class PlayerOverlay : Window
{
    internal HoverUpdate Hover { get; } = new();
    internal PointerLight PanelLight { get; }
    internal event Action? GlassLayoutChanged;

    public PlayerOverlay()
    {
        InitializeComponent();
        HoverImage.Rounded(Corners.Control);
        PanelLight = new PointerLight(Hover);
        LayerRoot.Children.Add(PanelLight);
        PanelLight.Attach(this);
        // Only error recovery actions may cover the rail in a short window.
        ErrorButtons.IsVisibleChanged += (_, _) => Panel.SetZIndex(HudChrome, ErrorButtons.IsVisible ? 1 : 0);
        Drawer.SizeChanged += (_, _) => ClipComments();
        NetworkBadge.SizeChanged += (_, _) => ClipComments();
        BadgeSlot.SizeChanged += (_, _) => PlaceMessage();
        Skip.SizeChanged += (_, _) => PlaceMessage();
        Skip.IsVisibleChanged += (_, _) =>
        {
            if (!Skip.IsVisible) ResetSkipFill();
            PlaceMessage();
        };
        SkipFill.SizeChanged += (_, e) =>
            SkipFill.Clip = new RectangleGeometry(new Rect(e.NewSize), Skip.Radius, Skip.Radius);
        FormatBadges.IsVisibleChanged += (_, _) => PlaceMessage();
    }

    internal void ResetSkipFill()
    {
        if (SkipFillScale.HasAnimatedProperties)
            SkipFillScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        SkipFillScale.ScaleX = 0;
        SkipFill.Visibility = Visibility.Collapsed;
    }

    internal void SetSkipFill(double progress, double remaining, bool hold)
    {
        if (!Skip.IsVisible) return;
        SkipFill.Visibility = Visibility.Visible;
        bool animate = !hold && SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;
        // Let the compositor run between player ticks. The fill may be a few
        // frames ahead when paused, so never slide backwards within one cue.
        double shown = SkipFillScale.ScaleX;
        progress = Math.Max(shown, progress);
        if (SkipFillScale.HasAnimatedProperties)
        {
            if (animate && progress - shown < .06) return;
            SkipFillScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        }
        SkipFillScale.ScaleX = progress;
        if (animate)
            SkipFillScale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(progress, 1, TimeSpan.FromSeconds(remaining)));
    }

    internal void SetNetworkSpeed(string? label)
    {
        NetworkSpeed.Text = label ?? string.Empty;
        var next = label == null ? Visibility.Collapsed : Visibility.Visible;
        if (NetworkBadge.Visibility == next) return;
        NetworkBadge.Visibility = next;
        Adapt();
    }

    private bool _pinned;

    internal void SetPinned(bool enabled)
    {
        _pinned = enabled;
        HudChrome.Visibility = TransportLayer.Visibility = Danmaku.Visibility =
            enabled ? Visibility.Collapsed : Visibility.Visible;
        if (enabled)
        {
            Drawer.Visibility = NetworkBadge.Visibility = Visibility.Collapsed;
            TopBar.Visibility = Bottom.Visibility = Visibility.Collapsed;
        }
        else
        {
            PinnedAction.Visibility = Visibility.Collapsed;
            Adapt();
        }
    }

    internal void Adapt()
    {
        if (_pinned) return;
        // All rail dimensions derive from the window alone. A drawer may open or
        // change its content during playback without shifting a single button.
        double width = ActualWidth;
        bool tiny = width < 520 || ActualHeight < 300;
        int edge = width < 790 || ActualHeight < 300 ? 16 : 24;
        int foot = tiny ? 8 : edge;
        TopBar.Height = tiny ? 64 : 104;
        Bottom.Height = tiny ? 76 : 88;
        double inset = Math.Max(edge, (width - 1460) * .5);
        Bottom.Margin = new(inset, 0, inset, foot);
        TransportShade.Height = Bottom.Height + foot + (tiny ? 24 : 56);
        ToolGroups.Height = tiny ? 44 : 48;
        VolumeGroup.Margin = tiny ? new(8, 0, 8, 0) : new(12, 0, 12, 0);
        Position.FontSize = tiny ? 12 : 13;
        ShowWhen(!tiny, Rate, Stats, Maximize, Minimize);
        ShowWhen(width >= 580, Previous, Next, Queue);
        ShowWhen(width >= 850, Volume, Chapters, Audio);
        ShowWhen(width >= 692, Subtitle, Comments, MediaDivider);
        ShowWhen(!tiny || width >= 580, MediaGroup);

        bool open = Drawer.Visibility == Visibility.Visible;
        bool shortWindow = ActualHeight < 360;
        // The compact speed readout has its own corner below the return key.
        // Narrow the drawer only when it would actually extend into that corner.
        double labelTop = tiny ? 48 : 68;
        NetworkBadge.Margin = new(edge, labelTop, 0, 0);
        double speedSlot = NetworkBadge.Visibility == Visibility.Visible ? NetworkBadge.Width + (tiny ? 8 : 12) : 0;
        Drawer.Width = Math.Min(368, Math.Max(0, width - 2 * inset - speedSlot));
        double aboveRail = Bottom.Height + foot + (tiny ? 8 : 12);
        Drawer.Margin = new(inset, shortWindow ? 8 : tiny ? 56 : 72, inset, aboveRail);
        DrawerBody.Margin = shortWindow ? new(12, 4, 12, 8) : Drawer.Width < 300 ? new(12) : new(20, 16, 20, 20);
        DrawerHeader.Margin = new(0, 0, 0, shortWindow ? 4 : 12);
        CloseDrawer.Height = CloseDrawer.Width = shortWindow ? 36 : 40;
        DrawerTitle.FontSize = shortWindow ? 17 : 19;
        double reserved = open ? Drawer.Width + inset : 0;
        double free = width - reserved;
        ShowWhen(!open || !shortWindow || free >= 88, HudChrome);
        ShowWhen(!open || free >= 240, Notices);
        ShowWhen(!open || !shortWindow, WindowActions);
        ShowWhen(!open || !shortWindow || free >= 164, NameLabel);
        TitleArea.Margin = new(edge, tiny ? 4 : 16, shortWindow && open ? reserved + edge : edge, 0);
        Status.Margin = new(0, 0, reserved, 0);
        StatusBody.Margin = tiny ? new(16, 8, 16, 8) : new(24, 16, 24, 16);
        StatusText.MaxHeight = Math.Max(40, ActualHeight - (tiny ? 176 : 240));
        BadgeSlot.Margin = new(edge + speedSlot, labelTop, edge + reserved, 0);
        BadgeSlot.MaxHeight = ActualHeight < 224 ? 20 : tiny ? 28 : 36;
        AcceptSkip.Height = tiny ? 40 : 44;
        MessageLabel.Margin = tiny ? new(12, 4, 12, 4) : new(16, 8, 16, 8);
        MessageLabel.FontSize = tiny ? 12.5 : 14;
        Skip.Margin = new(0, 0, inset, Bottom.Height + foot + (tiny ? 8 : 16));
        ClipComments();
        PlaceMessage();
    }

    internal void ResetDrawerMotion()
    {
        Drawer.BeginAnimation(OpacityProperty, null);
        DrawerItems.RenderTransform = Transform.Identity;
    }

    internal void SlideDrawerIn()
    {
        if (!SystemParameters.ClientAreaAnimation || SystemParameters.HighContrast)
        {
            ResetDrawerMotion();
            return;
        }

        // Keep the video lens, comment exclusion and close button at their final
        // bounds throughout. Only the list moves, within its 8 DIP right gutter.
        if (DrawerItems.RenderTransform is not TranslateTransform offset)
        {
            DrawerItems.RenderTransform = offset = new TranslateTransform();
            // Switching between already open menus should not flash the pane.
            Drawer.BeginAnimation(OpacityProperty, new DoubleAnimation(.35, 1, TimeSpan.FromMilliseconds(140))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            });
        }
        offset.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(DrawerItems.Margin.Right, 0,
            TimeSpan.FromMilliseconds(185))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        });
    }

    private void ClipComments()
    {
        // Match the layout-rounded HUD even before the next arrange pass.
        // In particular, 22 DIP lands on a half-pixel at 125% and 175%.
        var dpi = VisualTreeHelper.GetDpi(this);
        static double Snap(double n, double scale) => Math.Round(n * scale) / scale;
        Rect drawer = Rect.Empty;
        if (Drawer.Visibility == Visibility.Visible && Drawer.ActualHeight > 0)
        {
            double width = Snap(Drawer.Width, dpi.DpiScaleX);
            drawer = new Rect(ActualWidth - Snap(Drawer.Margin.Right, dpi.DpiScaleX) - width,
                ActualHeight - Snap(Drawer.Margin.Bottom, dpi.DpiScaleY) - Drawer.ActualHeight, width, Drawer.ActualHeight);
        }
        Rect speed = Rect.Empty;
        if (NetworkBadge.Visibility == Visibility.Visible)
        {
            speed = new Rect(Snap(NetworkBadge.Margin.Left, dpi.DpiScaleX), Snap(NetworkBadge.Margin.Top, dpi.DpiScaleY),
                Snap(NetworkBadge.Width, dpi.DpiScaleX), Snap(NetworkBadge.Height, dpi.DpiScaleY));
        }
        Danmaku.SetExclusions(drawer, speed, NetworkBadge.CornerRadius.TopLeft, Drawer.Radius);
    }

    private void PlaceMessage()
    {
        // The notice, the startup labels and both skip actions can all be present
        // at once, even when the video is in a 352 × 214 window.
        double edge = BadgeSlot.Margin.Left;
        double space = Math.Max(1, ActualWidth - edge - BadgeSlot.Margin.Right);
        double top = BadgeSlot.Margin.Top;
        double badges = FormatBadges.IsVisible ? BadgeSlot.ActualWidth + 12 : 0;
        bool hasSpeed = NetworkBadge.Visibility == Visibility.Visible;
        if (space - badges < 188 && (badges > 0 || hasSpeed))
        {
            top += Math.Max(badges > 0 ? BadgeSlot.ActualHeight : 0, hasSpeed ? NetworkBadge.Height : 0) + 4;
            edge = NetworkBadge.Margin.Left;
            space = Math.Max(1, ActualWidth - edge - BadgeSlot.Margin.Right);
            badges = 0;
        }
        double room = ActualHeight - Bottom.Margin.Bottom - Bottom.Height - top - 4;
        double reserve = Skip.IsVisible && room < 104 ? Skip.ActualWidth + 8 : 0;
        Message.Margin = new(edge, top, BadgeSlot.Margin.Right, 0);
        Message.MaxWidth = Math.Clamp(space - Math.Max(badges, reserve), 1, 560);
        Message.MaxHeight = Math.Max(1, room);
        GlassLayoutChanged?.Invoke();
    }

    private static void ShowWhen(bool visible, params UIElement[] elements)
    {
        foreach (var child in elements) child.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }
}
