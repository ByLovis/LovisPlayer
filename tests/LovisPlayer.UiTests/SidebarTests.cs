using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

internal static partial class Program
{
    private static async Task VerifySidebarAsync(MainWindow shell, FeaturedCarousel carousel, string path, bool record = false)
    {
        var home = shell.Page;
        var play = Descendants<Button>(carousel).Single(b => b.Style == shell.FindResource("SpotlightPlay"));
        double Left(FrameworkElement item) => item.TranslatePoint(default, shell).X;
        double smallestGap = double.PositiveInfinity;
        double maximumDrift = 0;
        int samples = 0;
        Rect VisualBounds(FrameworkElement element) =>
            element.TransformToAncestor(shell).TransformBounds(new Rect(element.RenderSize));
        Dictionary<FrameworkElement, Rect> Rows()
        {
            var elements = new Dictionary<FrameworkElement, Rect>();
            foreach (var row in Descendants<HorizontalShelf>(shell.Page))
            {
                var bounds = VisualBounds(row);
                if (bounds.Top >= shell.ActualHeight || bounds.Bottom <= 0) continue;
                elements.Add(row, bounds);
                foreach (var frame in Descendants<RatioBox>(row).Take(2))
                {
                    elements.Add(frame, VisualBounds(frame));
                    if (frame.Parent is StackPanel body && body.Children.Count > 1 && body.Children[1] is TextBlock label)
                        elements.Add(label, VisualBounds(label));
                }
            }
            return elements;
        }
        var homeButton = FindButtons(shell.MainNav, "首页").Single();
        var glyph = (TextBlock)((DockPanel)homeButton.Content).Children[0];
        var label = (TextBlock)((DockPanel)homeButton.Content).Children[1];
        double IconCentre() => Left(glyph) + glyph.ActualWidth * .5;
        void CheckHeader()
        {
            var logo = VisualBounds(shell.BrandImage);
            var toggle = VisualBounds(shell.SidebarGlass);
            var target = VisualBounds(shell.CollapseSidebar);
            var history = VisualBounds(shell.HistoryGlass);
            if (!shell.BrandImage.IsVisible || shell.BrandImage.Source == null || shell.BrandGroup.Opacity != 1 ||
                shell.BrandImage.Opacity != 1 || logo.Width < 23 || logo.Height < 23 ||
                Math.Abs(logo.Left + logo.Width / 2 - IconCentre()) > 1.25)
                throw new TestFailure($"The logo moved, faded or disappeared during a rail transition ({logo}).");
            if (!shell.SidebarGlass.IsConnected || !shell.SidebarGlass.IsVisible ||
                !shell.ChromeHeader.IsAncestorOf(shell.CollapseSidebar) ||
                !shell.SidebarGlass.IsAncestorOf(shell.CollapseSidebar) ||
                shell.SidebarGlass.Parent != shell.HistoryGlass.Parent || shell.SidebarGlass.Radius != shell.HistoryGlass.Radius ||
                Math.Abs(toggle.Width - 40) > 1 || Math.Abs(toggle.Height - history.Height) > 1 ||
                Math.Abs(toggle.Top - history.Top) > 1 || Math.Abs(history.Left - toggle.Right - 12) > 1 ||
                (toggle.TopLeft - target.TopLeft).Length > 1 || (toggle.BottomRight - target.BottomRight).Length > 1 ||
                AutomationProperties.GetAcceleratorKey(shell.CollapseSidebar) != "Ctrl+B")
                throw new TestFailure($"Expected an independent sidebar button left of history: {toggle}, {target}, {history}.");
            if (Left(shell.SearchBorder) - history.Right < 56 ||
                Left(shell.SearchBorder) + shell.SearchBorder.ActualWidth > Left(shell.WindowGlass))
                throw new TestFailure("Title-bar commands overlap or leave no room for dragging.");
        }

        void VerifyControls(bool collapsed, FrameworkElement aligned)
        {
            CheckHeader();
            if (shell.SidebarMotion != null || shell.RailSlide.HasAnimatedProperties ||
                !shell.NavigationGlass.IsVisible || !shell.NavigationGlass.IsConnected || !shell.NavigationGlass.IsHitTestVisible ||
                shell.NavigationGlass.Opacity != 1 || !shell.CollapseSidebar.IsVisible || !homeButton.IsVisible ||
                shell.LibraryLabel.IsVisible == collapsed || label.IsVisible == collapsed || shell.BrandLabel.IsVisible == collapsed ||
                (homeButton.ToolTip != null) != collapsed || AutomationProperties.GetName(shell.CollapseSidebar) != (collapsed ? "展开侧栏" : "收起侧栏") ||
                shell.Sidebar.Width.Value != (collapsed ? shell.IconInset : shell.ExpandedInset) ||
                Math.Abs(IconCentre() - 52) > 1.25)
                throw new TestFailure($"Sidebar lost icon, label, input or glass connection. Icon centre {IconCentre():F2}, " +
                    $"button left {Left(shell.CollapseSidebar):F2}, width {shell.Sidebar.Width.Value:F2}.");
            if (FindButtons(shell, "首页").Count(b => b.IsVisible) != 1)
                throw new TestFailure("Expected one visible Home command in each navigation mode.");
            double expected = shell.Sidebar.Width.Value + shell.PageGutter;
            if (Math.Abs(Left(shell.SidebarGlass) - expected) > 1.25 || Math.Abs(Left(aligned) - expected) > 1.25 ||
                Math.Abs(shell.Page.Margin.Left - expected) > 1.25)
                throw new TestFailure($"Misaligned content after toggling the sidebar at {shell.ActualWidth:F0} DIP. " +
                    $"Expected {expected}, got {Left(shell.SidebarGlass)}, {Left(aligned)}.");
            foreach (var button in new[] { shell.CollapseSidebar, homeButton })
            {
                Point at = button.TranslatePoint(new Point(button.ActualWidth / 2, button.ActualHeight / 2), shell);
                var hit = shell.InputHitTest(at) as DependencyObject;
                if (hit == null || hit != button && !button.IsAncestorOf(hit) || button.ActualWidth < 32 ||
                    button.FocusVisualStyle != shell.FindResource("KeyboardCue"))
                    throw new TestFailure("Sidebar command is unreachable or lacks its keyboard-only cue.");
            }
            var caret = shell.SearchField.GetRectFromCharacterIndex(0);
            if (!shell.SearchHint.IsVisible || shell.SearchHint.ActualWidth < 91 || caret.IsEmpty)
                throw new TestFailure($"Search placeholder clipped or insertion point missing ({shell.SearchHint.ActualWidth:F1} DIP).");
            double gap = Left(shell.SearchHint) - shell.SearchField.TranslatePoint(caret.TopRight, shell).X;
            smallestGap = Math.Min(smallestGap, gap);
            if (gap < 2 || gap > 7) throw new TestFailure($"The search caret gap is {gap:F2} DIP.");
        }

        async Task ToggleAsync(Button button, FrameworkElement aligned, string? frame = null)
        {
            bool closing = shell.BrandLabel.IsVisible;
            bool animated = SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;
            var surface = Descendants<BackdropSurface>(shell.Page).Single();
            var artwork = surface.TranslatePoint(default, shell);
            var viewport = surface.RenderSize;
            double top = aligned.TranslatePoint(default, shell).Y;
            var fixedControls = new[] { shell.SearchBorder, shell.WindowGlass }.Cast<FrameworkElement>()
                .Concat(FindButtons(shell.Page, "查看全部")).ToDictionary(t => t, Left);
            var initial = Rows();
            var probe = new List<(double Fraction, Dictionary<FrameworkElement, Rect> Bounds)>();
            if (record && frame != null) await CaptureAsync(shell, $"sidebar-{frame}-00", 0);
            Fire(button);
            if (animated != (shell.SidebarMotion != null))
                throw new TestFailure("Sidebar animation ignored the active motion policy.");
            if ((frame != null || shell.Page == home) && shell.SidebarMotion is { } clock)
            {
                var controller = clock.Controller!;
                controller.Pause();
                await Until(() => clock.IsPaused && clock.CurrentTime.HasValue);
                double previous = closing ? 0 : shell.IconInset - shell.ExpandedInset;
                double width = shell.Page.ActualWidth;
                var duration = clock.Timeline.Duration.TimeSpan;
                // Sample the WPF clock independently of the machine's refresh rate.
                int steps = record && frame != null ? (int)Math.Round(duration.TotalSeconds * 60) : 5;
                for (int i = 1; i < steps; i++)
                {
                    controller.SeekAlignedToLastTick(duration * ((double)i / steps), TimeSeekOrigin.BeginTime);
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    shell.UpdateLayout();
                    CheckHeader();
                    double x = shell.RailSlide.X;
                    double inset = x + shell.ExpandedInset, anchor = inset + shell.PageGutter;
                    double right = Left(shell.NavigationGlass) + shell.NavigationGlass.ActualWidth;
                    bool Near(double a, double b) => Math.Abs(a - b) <= 1.25;
                    if (clock != shell.SidebarMotion || (closing ? x >= previous : x <= previous) ||
                        !Near(right, inset) || !Near(Left(shell.SidebarGlass), anchor) || !Near(Left(aligned), anchor) ||
                        !Near(Left(shell.Page), anchor) || !Near(aligned.TranslatePoint(default, shell).Y, top) ||
                        (surface.TranslatePoint(default, shell) - artwork).Length > 1.25 || surface.RenderSize != viewport ||
                        !Near(shell.Page.ActualWidth, width) || fixedControls.Any(p => !Near(Left(p.Key), p.Value)) ||
                        !shell.NavigationGlass.IsHitTestVisible || !shell.NavigationGlass.IsVisible || !Near(IconCentre(), 52) ||
                        !homeButton.IsVisible || !shell.CollapseSidebar.IsVisible || !Near(Left(shell.NavigationGlass), 16))
                        throw new TestFailure($"Sidebar motion {frame} at {i}/{steps} lost alignment, input or continuity. " +
                            $"Rail X {previous:F1} → {x:F1}, header {Left(shell.SidebarGlass):F1}, content {Left(aligned):F1}.");
                    double progress = x / (shell.IconInset - shell.ExpandedInset);
                    probe.Add((closing ? progress : 1 - progress, Rows()));
                    if (record && frame != null) await CaptureAsync(shell, $"sidebar-{frame}-{i:D2}", 0);
                    previous = x;
                }
                controller.Resume();
            }
            await Until(() => shell.SidebarMotion == null, () => "Sidebar animation did not settle.");
            await Idle(shell);
            var final = Rows();
            foreach (var (fraction, observed) in probe)
                foreach (var (item, start) in initial)
                {
                    if (!observed.TryGetValue(item, out var sample) || !final.TryGetValue(item, out var end)) continue;
                    double Error(double a, double b, double value) => Math.Abs(a + fraction * (b - a) - value);
                    var drift = Math.Max(Error(start.X, end.X, sample.X), Error(start.Y, end.Y, sample.Y));
                    if (item is not TextBlock) drift = Math.Max(drift, Error(start.Width, end.Width, sample.Width));
                    drift = Math.Max(drift, Error(start.Height, end.Height, sample.Height));
                    if (drift > 1.25)
                        throw new TestFailure($"Shelf drift at {shell.ActualWidth} DIP ({item.GetType().Name}): " +
                            $"{start} → {end}, fraction={fraction:F3}, actual={sample}, error={drift:F2}.");
                    maximumDrift = Math.Max(maximumDrift, drift);
                    samples++;
                }
            if (final.Keys.Any(e => !e.RenderTransform.Value.IsIdentity)) throw new TestFailure("A settled row retained a transform.");
            if (record && frame != null) await CaptureAsync(shell, $"sidebar-{frame}-end", 0);
        }

        VerifyControls(false, play);
        shell.SearchField.Text = " ";
        if (shell.SearchHint.Visibility != Visibility.Collapsed || shell.ClearSearch.Visibility != Visibility.Visible)
            throw new TestFailure("A blank text selection overlaps the search hint.");
        shell.SearchField.Clear();
        await Idle(shell);
        bool sample = true;
        double minimum = shell.MinWidth;
        foreach (int width in new[] { 1290, 852, 1071, 1069, 1860, 1290 })
        {
            shell.MinWidth = width > SystemParameters.MaximumWindowTrackWidth ? width : minimum;
            shell.Width = width;
            await Idle(shell);
            if (Math.Abs(shell.ActualWidth - width) > 1) throw new TestFailure($"Sidebar width {width} was clamped.");
            VerifyControls(false, play);
            await ToggleAsync(shell.CollapseSidebar, play, sample ? "closing" : null);
            VerifyControls(true, play);
            if (shell.Page != home || new SettingsStore(path).Value.SidebarCollapsed != true)
                throw new TestFailure("Collapse discarded Home or was not saved.");
            if (width == 1290) await CaptureAsync(shell, "library-collapsed", 260);
            if (width == 852) await CaptureAsync(shell, "compact-collapsed", 260);
            await ToggleAsync(shell.CollapseSidebar, play, sample ? "opening" : null);
            sample = false;
            VerifyControls(false, play);
        }

        // The detail backdrop always spans both columns, even if its width is
        // clamped. The poster still has to move when the rail is toggled.
        await ClickAsync(shell, "查看详情");
        var detail = shell.Page;
        var stage = (MainWindow.SpotlightStage)detail.Spotlight!;
        var posterRow = (Grid)stage.Children[^1];
        VerifyControls(false, posterRow);
        shell.Scroller.ScrollToVerticalOffset(52);
        await Idle(shell);
        var offset = shell.Scroller.VerticalOffset;
        await ToggleAsync(shell.CollapseSidebar, posterRow, "detail");
        VerifyControls(true, posterRow);
        if (shell.Page != detail || Math.Abs(shell.Scroller.VerticalOffset - offset) > 1)
            throw new TestFailure("Collapse reset the scrolled detail.");
        await CaptureAsync(shell, "detail-collapsed", 260);
        await InvokeAsync(shell, homeButton);
        await Until(() => shell.Page.FeaturedId != null);
        if (!homeButton.IsVisible || shell.Breadcrumb.Text != "首页")
            throw new TestFailure("Home in the icon rail did not open Home.");
        await InvokeAsync(shell, shell.BackButton);
        if (shell.Page != detail) throw new TestFailure("Collapsed navigation rebuilt the cached detail.");
        VerifyControls(true, posterRow);
        await InvokeAsync(shell, shell.BackButton);
        if (shell.Page != home) throw new TestFailure("Collapsed navigation rebuilt the cached carousel.");
        VerifyControls(true, play);
        shell.SearchField.Text = "即将执行的搜索";
        await InvokeAsync(shell, homeButton);
        await Task.Delay(540);
        if (shell.SearchField.Text.Length > 0 || shell.Page != home)
            throw new TestFailure("A delayed search navigated away after pressing Home.");
        // Reverse close to the middle of the travel. A new command must start at
        // the displayed position, even before the first clock could finish.
        if (SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast)
        {
            Fire(shell.CollapseSidebar);
            var clock = shell.SidebarMotion!;
            clock.Controller!.Pause();
            await Until(() => clock.IsPaused && clock.CurrentTime.HasValue);
            clock.Controller.SeekAlignedToLastTick(clock.Timeline.Duration.TimeSpan * .29, TimeSeekOrigin.BeginTime);
            await Idle(shell);
            double x = shell.RailSlide.X;
            if (x < -124 || x > -12) throw new TestFailure("The reversal probe missed the middle of the animation.");
            var interrupted = Rows();
            Fire(shell.CollapseSidebar);
            var reverse = shell.SidebarMotion!;
            reverse.Controller!.Pause();
            await Until(() => reverse.IsPaused && reverse.CurrentTime.HasValue);
            reverse.Controller.SeekAlignedToLastTick(TimeSpan.Zero, TimeSeekOrigin.BeginTime);
            await Idle(shell);
            foreach (var (element, before) in interrupted)
            {
                var after = VisualBounds(element);
                if ((after.TopLeft - before.TopLeft).Length > 1.25 || Math.Abs(after.Height - before.Height) > 1.25)
                    throw new TestFailure($"Sidebar reversal moved {element.GetType().Name} from {before} to {after}.");
            }
            reverse.Controller.Resume();
            if (Math.Abs(shell.RailSlide.X - x) > 1 || shell.SidebarMotion == clock)
                throw new TestFailure("Reversing the sidebar jumped back to an endpoint.");
            await Until(() => shell.SidebarMotion == null);
            await Idle(shell);
            VerifyControls(true, play);
        }

        // Reverse before even the first rendering tick.
        Fire(shell.CollapseSidebar);
        Fire(shell.CollapseSidebar);
        Fire(shell.CollapseSidebar);
        await Until(() => shell.SidebarMotion == null);
        await Idle(shell);
        VerifyControls(false, play);
        if (shell.NavigationGlass.Opacity != 1 || new SettingsStore(path).Value.SidebarCollapsed != false)
            throw new TestFailure("Rapid sidebar toggles left a stale opacity or saved the wrong mode.");
        foreach (var mode in new[] { GlassAppearance.Lightweight, GlassAppearance.Opaque })
        {
            LiquidGlass.SetAppearance(shell, mode);
            await ToggleAsync(shell.CollapseSidebar, play);
            VerifyControls(true, play);
            await ToggleAsync(shell.CollapseSidebar, play);
            VerifyControls(false, play);
        }
        LiquidGlass.SetAppearance(shell, GlassAppearance.Automatic);

        Fire(shell.CollapseSidebar);
        shell.Width = 950;
        await Idle(shell);
        VerifyControls(true, play);
        Fire(shell.CollapseSidebar);
        shell.Width = 1290;
        await Idle(shell);
        VerifyControls(false, play);

        // A partially translated page must never return from the history cache.
        Fire(shell.CollapseSidebar);
        await ClickAsync(shell, "查看详情");
        await InvokeAsync(shell, shell.BackButton);
        if (shell.Page != home) throw new TestFailure("Sidebar interruption evicted the previous page.");
        VerifyControls(true, play);
        await ToggleAsync(shell.CollapseSidebar, play);
        VerifyControls(false, play);
        if (SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast)
        {
            if (samples < 10) throw new TestFailure("No visible rows were sampled.");
            Console.WriteLine($"  Shelf covers, viewport and text · {samples} bounds, largest drift {maximumDrift:F2} DIP.");
        }
        Console.WriteLine($"PASS  Independent sidebar button, anchored logo at 6 widths, accessible targets, restored details + Home and search caret gap ≥ {smallestGap:F2} DIP.");
    }
}
