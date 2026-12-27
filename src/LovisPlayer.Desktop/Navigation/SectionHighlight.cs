using System.Windows.Automation;
using System.Windows.Media.Animation;

namespace LovisPlayer.Desktop;

public partial class MainWindow
{
    private Button? _highlighted;
    private double _selectionY;
    internal ClockGroup? SelectionMotion { get; private set; }
    private static readonly (string Title, string Icon, Route Route)[] Sections =
    [
        ("首页", Glyph.Home, Route.Home),
        ("我的收藏", Glyph.Heart, Route.Favorites),
        ("播放历史", Glyph.History, Route.History),
        ("媒体源", Glyph.Sources, Route.Sources)
    ];

    private static TextBlock NavLabel(Button button) => (TextBlock)((DockPanel)button.Content).Children[1];

    private void FitNavButton(Button button)
    {
        var label = NavLabel(button);
        label.Visibility = _sidebarCollapsed && _sidebarClock == null ? Visibility.Collapsed : Visibility.Visible;
        label.Opacity = LibraryLabel.Opacity;
        label.RenderTransform = _labelSlide;
        button.ToolTip = _sidebarCollapsed ? label.Text : null;
    }

    private void MarkNavButton(Button button, bool selected)
    {
        if (button.Parent == Footer)
            button.Style = (Style)FindResource(selected ? "GlassSelection" : "Quiet");
        button.Foreground = ColorOf(selected ? "Text" : "Body");
        button.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
        var icon = (TextBlock)((DockPanel)button.Content).Children[0];
        icon.Foreground = ColorOf(selected ? "BrandAccent" : "Body");
        AutomationProperties.SetItemStatus(button, selected ? "当前页面" : "");
    }

    // Both groups share one motion. The library lens lives inside its own scroll
    // viewport, so a long list can never paint over the header or footer.
    private void HighlightSection(Button? selected)
    {
        if (selected == _highlighted) return;
        var previous = _highlighted;
        _highlighted = selected;
        if (previous != null) MarkNavButton(previous, false);
        if (selected != null) MarkNavButton(selected, true);
        var panel = selected?.Parent as StackPanel;
        NavPill.Visibility = panel == MainNav ? Visibility.Visible : Visibility.Collapsed;
        LibraryPill.Visibility = panel == Libraries ? Visibility.Visible : Visibility.Collapsed;

        // A second click can arrive between any two frames, including before
        // the first tick. Save all three displayed values before removing clocks.
        double start = NavTravel.Y, scaleX = NavStretch.ScaleX, scaleY = NavStretch.ScaleY;
        FinishSelectionMotion();
        if (selected == null || panel == null || panel == Footer) return;
        if (panel == Libraries && selected.IsVisible && LibraryScroller.ScrollableHeight > 0)
        {
            LibraryScroller.StopMotion();
            selected.BringIntoView();
        }
        double stride = selected.Height + selected.Margin.Top + selected.Margin.Bottom;
        _selectionY = panel.Children.IndexOf(selected) * stride;
        Optics.Refresh();
        if (previous?.Parent != panel || !NavigationGlass.IsVisible ||
            !SystemParameters.ClientAreaAnimation || SystemParameters.HighContrast ||
            LiquidGlass.GetAppearance(this) != GlassAppearance.Automatic ||
            Math.Abs(start - _selectionY) < .5 && Math.Abs(scaleY - 1) < .01)
        {
            NavTravel.Y = _selectionY;
            return;
        }

        static DoubleAnimationUsingKeyFrames Stretch(double from, double peak)
        {
            var bounce = new DoubleAnimationUsingKeyFrames();
            bounce.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, TimeSpan.Zero));
            bounce.KeyFrames.Add(new EasingDoubleKeyFrame(peak, TimeSpan.FromMilliseconds(88),
                new CubicEase { EasingMode = EasingMode.EaseOut }));
            bounce.KeyFrames.Add(new EasingDoubleKeyFrame(1, TimeSpan.FromMilliseconds(365),
                new BackEase { Amplitude = .99, EasingMode = EasingMode.EaseOut }));
            return bounce;
        }

        // Keep long library jumps within the same stretch and overshoot bounds
        // as the four main commands.
        double rows = Math.Abs(start - _selectionY) / stride;
        var motion = new ParallelTimeline();
        motion.Children.Add(new DoubleAnimation(start, _selectionY, TimeSpan.FromMilliseconds(335))
        {
            EasingFunction = new BackEase { Amplitude = .48 * 3 / Math.Max(3, rows), EasingMode = EasingMode.EaseOut }
        });
        motion.Children.Add(Stretch(scaleX, .966));
        motion.Children.Add(Stretch(scaleY, 1.12 + Math.Min(3, rows) * .06));
        var clock = motion.CreateClock();
        SelectionMotion = clock;
        clock.Completed += SelectionCompleted;
        NavTravel.Y = start;
        NavStretch.ScaleX = scaleX;
        NavStretch.ScaleY = scaleY;
        NavTravel.ApplyAnimationClock(TranslateTransform.YProperty, (AnimationClock)clock.Children[0]);
        NavStretch.ApplyAnimationClock(ScaleTransform.ScaleXProperty, (AnimationClock)clock.Children[1]);
        NavStretch.ApplyAnimationClock(ScaleTransform.ScaleYProperty, (AnimationClock)clock.Children[2]);
    }

    private void SelectionCompleted(object? sender, EventArgs args)
    {
        if (sender == SelectionMotion) FinishSelectionMotion();
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        // The same revision also covers live high contrast and reduced motion changes.
        if (SelectionMotion != null && (e.Property == LiquidGlass.AppearanceProperty || e.Property == LiquidGlass.RevisionProperty))
            FinishSelectionMotion();
    }

    private void FinishSelectionMotion()
    {
        if (SelectionMotion is not { } clock) return;
        SelectionMotion = null;
        clock.Completed -= SelectionCompleted;
        clock.Controller?.Remove();
        NavTravel.ApplyAnimationClock(TranslateTransform.YProperty, null);
        NavStretch.ApplyAnimationClock(ScaleTransform.ScaleXProperty, null);
        NavStretch.ApplyAnimationClock(ScaleTransform.ScaleYProperty, null);
        NavTravel.Y = _selectionY;
        NavStretch.ScaleX = NavStretch.ScaleY = 1;
        Optics.Refresh();
    }
}
