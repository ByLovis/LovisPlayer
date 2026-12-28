using System.Windows.Automation;
using System.Windows.Media.Animation;

namespace LovisPlayer.Desktop;

public partial class MainWindow
{
    internal double ExpandedInset => 224;
    internal double IconInset => 88;
    private double ContentInset => _sidebarCollapsed ? IconInset : ExpandedInset;
    private readonly TranslateTransform _contentSlide = new();
    private readonly TranslateTransform _counterSlide = new();
    private readonly TranslateTransform _labelSlide = new();
    private readonly TranslateTransform _commandSlide = new();
    internal TranslateTransform RailSlide { get; } = new();
    private AnimationClock? _sidebarClock;
    private SidebarRows? _sidebarRows;
    private bool _sidebarToggleDown;
    internal AnimationClock? SidebarMotion => _sidebarClock;

    private void Adapt(bool animate = false)
    {
        bool compact = ActualWidth < 1070;
        // Reserve space for dragging and the page title even with labels in
        // the smallest window. The right-hand groups stay put as the rail moves.
        double searchWidth = compact ? Math.Clamp(ActualWidth - 706, 146, 216) : 280;
        if (SearchBorder.Width != searchWidth)
        {
            SearchBorder.Width = searchWidth;
            SearchShortcut.Width = searchWidth < 188 ? 0 : 36;
        }
        bool icons = Options.SidebarCollapsed ?? compact;
        if (_started && _compact == compact && _sidebarCollapsed == icons) return;
        double start = RailSlide.X, end = icons ? IconInset - ExpandedInset : 0;
        bool transition = animate && Math.Abs(end - start) >= .5 && IsVisible &&
            WindowState != WindowState.Minimized && SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;
        var rows = transition && Scroller.Content is PageContent content &&
            (content.Spotlight != null || content.Children.OfType<TilePanel>().Any(g => g.IsPosterWall))
            ? new SidebarRows(content, Scroller, _sidebarRows, start - end) : null;
        RemoveSidebarClock();
        _compact = compact;
        _sidebarCollapsed = icons;
        SidebarGlass.Margin = new(PageGutter, 0, 12, 0);
        WindowGlass.Margin = new(12, 0, PageGutter, 0);
        AlignPage(Page);
        if (Scroller.Content is PageContent visible && visible != Page) AlignPage(visible);

        AddLibrary.RenderTransform = _commandSlide;
        BrandLabel.RenderTransform = LibraryLabel.RenderTransform = _labelSlide;
        CollapseSidebar.Content = icons ? "M 10.3,5.6 L 12.7,8 L 10.3,10.4" : "M 12.7,5.6 L 10.3,8 L 12.7,10.4";
        string title = icons ? "展开侧栏" : "收起侧栏";
        AutomationProperties.SetName(CollapseSidebar, title);
        CollapseSidebar.ToolTip = title + "  Ctrl+B";

        if (!transition)
        {
            SettleSidebar();
            return;
        }

        // Retarget from the current geometry, including partially faded labels.
        // The same buttons keep keyboard focus, hit testing and selection throughout.
        double distance = Math.Abs(end - start) / (ExpandedInset - IconInset);
        var duration = TimeSpan.FromMilliseconds((icons ? 255 : 300) * Math.Sqrt(distance));
        var slide = new DoubleAnimationUsingKeyFrames { Duration = duration };
        slide.KeyFrames.Add(new DiscreteDoubleKeyFrame(start, TimeSpan.Zero));
        slide.KeyFrames.Add(new SplineDoubleKeyFrame(end, duration, new KeySpline(.28, .06, .19, 1)));
        _sidebarRows = rows;
        rows?.Attach();
        _sidebarClock = slide.CreateClock();
        _sidebarClock.Completed += SidebarCompleted;
        UpdateNavMode();
        RailSlide.X = start;
        RailSlide.Changed += SidebarFrame;
        RailSlide.ApplyAnimationClock(TranslateTransform.XProperty, _sidebarClock);
        PositionSidebar();
    }

    private void GuardSidebarDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // The toggle moves away before a second mouse-down. Do not pass that
        // second click through to a title-bar command now under the pointer.
        bool toggle = e.OriginalSource is Visual visual &&
            (visual == CollapseSidebar || CollapseSidebar.IsAncestorOf(visual));
        if (e.ClickCount == 1) _sidebarToggleDown = toggle;
        else if (_sidebarToggleDown && !toggle) e.Handled = true;
    }

    private void ToggleSidebarClick(object sender, RoutedEventArgs e) => ToggleSidebar();

    private void ToggleSidebar()
    {
        ClaimVisiblePage();
        Options.SidebarCollapsed = !_sidebarCollapsed;
        Adapt(animate: true);
        _app.Save();
    }

    private void SidebarFrame(object? sender, EventArgs args) => PositionSidebar();

    private void UpdateNavMode()
    {
        BrandLabel.Visibility = LibraryLabel.Visibility =
            _sidebarCollapsed && _sidebarClock == null ? Visibility.Collapsed : Visibility.Visible;
        foreach (var group in new[] { MainNav, Libraries, Footer })
            foreach (Button button in group.Children) FitNavButton(button);
    }

    private void PositionSidebar()
    {
        // Only the small rail and title strip resize each frame. The icon column
        // stays fixed while its glass widens, and labels fade before they can crowd it.
        double inset = Math.Clamp(ExpandedInset + RailSlide.X, IconInset, ExpandedInset);
        double open = (inset - IconInset) / (ExpandedInset - IconInset);
        _contentSlide.X = inset - ContentInset;
        _counterSlide.X = -_contentSlide.X;
        _sidebarRows?.Update(_contentSlide.X);
        Sidebar.Width = new(inset);
        NavigationGlass.Width = inset - NavigationGlass.Margin.Left;

        static double Reveal(double value)
        {
            double x = Math.Clamp(value, 0, 1);
            return x * x * (3 - 2 * x);
        }
        double opacity = Reveal((open - .42) / .5);
        _commandSlide.X = (open - 1) * 7;
        _labelSlide.X = (opacity - 1) * 6;
        BrandLabel.Opacity = Reveal((open - .72) / .28);
        if (LibraryLabel.Opacity != opacity)
        {
            LibraryLabel.Opacity = opacity;
            void Fade(Panel panel)
            {
                foreach (Button button in panel.Children) NavLabel(button).Opacity = opacity;
            }
            Fade(MainNav);
            Fade(Libraries);
            Fade(Footer);
        }
        PageLight.Refresh();
    }

    private void SidebarCompleted(object? sender, EventArgs args)
    {
        if (sender == _sidebarClock) FinishSidebarMotion();
    }

    private void RemoveSidebarClock()
    {
        if (_sidebarClock == null) return;
        _sidebarRows?.Detach();
        _sidebarRows = null;
        RailSlide.Changed -= SidebarFrame;
        _sidebarClock.Completed -= SidebarCompleted;
        _sidebarClock.Controller?.Remove();
        _sidebarClock = null;
        RailSlide.ApplyAnimationClock(TranslateTransform.XProperty, null);
    }

    private void FinishSidebarMotion()
    {
        if (_sidebarClock == null) return;
        RemoveSidebarClock();
        SettleSidebar();
    }

    private void SettleSidebar()
    {
        RailSlide.X = ContentInset - ExpandedInset;
        PositionSidebar();
        UpdateNavMode();
        Optics.Refresh();
    }
}
