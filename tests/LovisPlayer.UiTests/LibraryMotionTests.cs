using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

internal static partial class Program
{
    private static async Task LibraryMotionAsync(bool selectionOnly = false)
    {
        var root = Directory.CreateTempSubdirectory("LovisPlayer-layout-");
        try
        {
            var handler = new LibraryHandler { WithRecommendations = true, GalleryCount = 48 };
            if (selectionOnly && _captures != null) handler.UseTitleArt();
            using var services = new PlayerServices(root.FullName, new HttpClient(handler));
            var profile = LibraryHandler.CreateSource();
            services.Settings.Sources.Add(profile);
            services.Select(profile);
            var shell = new MainWindow(services)
            {
                Width = 1290,
                Height = 838,
                Left = -24000,
                Top = -24000,
                WindowStartupLocation = WindowStartupLocation.Manual,
                ShowInTaskbar = false,
                ShowActivated = false
            };
            try
            {
                shell.Show();
                await Idle(shell);
                await Until(() => shell.Page.FeaturedId != null && Posters(shell) > 1);
                if (selectionOnly && _captures != null) await CaptureLibrarySelectionAsync(shell);
                if (!selectionOnly)
                {
                    await VerifyCarouselAsync(shell, handler, profile, root.FullName);
                    await VerifyStableDetailsAsync(shell, handler);
                }
                await VerifyLibrarySelectionAsync(shell);
            }
            finally { shell.Close(); }
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task VerifyLibrarySelectionAsync(MainWindow shell)
    {
        var movie = FindButtons(shell.Libraries, "电影").Single();
        var shows = FindButtons(shell.Libraries, "剧集").Single();
        bool animated = SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;

        void CheckTarget(Button selected)
        {
            bool iconsOnly = !shell.BrandLabel.IsVisible;
            if (!shell.NavigationGlass.IsVisible || !shell.CollapseSidebar.IsVisible || !shell.BrandImage.IsVisible ||
                !shell.LibraryPill.IsVisible || shell.NavPill.IsVisible || shell.LibraryPill.IsHitTestVisible ||
                shell.LibraryPill.RenderTransform != shell.NavPill.RenderTransform ||
                FindButtons(shell.Libraries, "电影").Single() != movie || FindButtons(shell.Libraries, "剧集").Single() != shows)
                throw new TestFailure("Library navigation replaced a command or detached the shared indicator.");
            foreach (var button in new[] { movie, shows })
            {
                var point = button.TranslatePoint(new Point(button.ActualWidth / 2, button.ActualHeight / 2), shell);
                var hit = shell.InputHitTest(point) as DependencyObject;
                if (hit == null || hit != button && !button.IsAncestorOf(hit) ||
                    AutomationProperties.GetItemStatus(button) != (button == selected ? "当前页面" : "") ||
                    button.FocusVisualStyle != shell.FindResource("KeyboardCue") ||
                    (button.ToolTip != null) != iconsOnly)
                    throw new TestFailure("A library button lost its hit area, current-page status or compact label.");
            }
        }

        async Task Settled(Button selected)
        {
            await Until(() => shell.SelectionMotion == null && shell.SidebarMotion == null);
            await Idle(shell);
            CheckTarget(selected);
            if (shell.NavTravel.HasAnimatedProperties || shell.NavStretch.HasAnimatedProperties ||
                shell.NavStretch.ScaleX != 1 || shell.NavStretch.ScaleY != 1 ||
                (shell.LibraryPill.TranslatePoint(default, selected) - new Point()).Length > 1.25 ||
                Math.Abs(shell.LibraryPill.ActualWidth - selected.ActualWidth) > 1.25)
                throw new TestFailure("The library selection did not settle on the intended row.");
        }

        await InvokeAsync(shell, movie);
        foreach (var width in new[] { 1290, 892 })
        {
            shell.Width = width;
            await Settled(movie);
            if (shell.BrandLabel.IsVisible != (width == 1290))
                throw new TestFailure($"Unexpected automatic library rail layout at {width} DIP.");
            Fire(shows);
            if ((shell.SelectionMotion != null) != animated) throw new TestFailure("Unexpected library motion policy.");
            if (shell.SelectionMotion is { } clock)
            {
                var controller = clock.Controller!;
                controller.Pause();
                await Until(() => clock.IsPaused && clock.CurrentTime.HasValue);
                controller.SeekAlignedToLastTick(TimeSpan.FromMilliseconds(88), TimeSeekOrigin.BeginTime);
                await Idle(shell);
                CheckTarget(shows);
                double y = shell.NavTravel.Y, sx = shell.NavStretch.ScaleX, sy = shell.NavStretch.ScaleY;
                if (y is <= 1 or >= 47 || sx >= .99 || sy < 1.15)
                    throw new TestFailure($"Library selection did not stretch in transit ({y:F2}, {sx:F2}, {sy:F2}).");
                Fire(movie);
                if (shell.SelectionMotion == null || shell.SelectionMotion == clock ||
                    Math.Abs(shell.NavTravel.Y - y) > .5 || Math.Abs(shell.NavStretch.ScaleX - sx) > .01 ||
                    Math.Abs(shell.NavStretch.ScaleY - sy) > .01)
                    throw new TestFailure("Reversing the library selection jumped to an endpoint.");
            }
            else Fire(movie);
            await Settled(movie);
            Fire(shows);
            Fire(movie);
            Fire(shows);
            await Settled(shows);
            await InvokeAsync(shell, shell.BackButton);
            await Settled(movie);
        }

        async Task ToggleDuringSelection(Button target)
        {
            bool wasExpanded = shell.BrandLabel.IsVisible;
            Fire(target);
            Fire(shell.CollapseSidebar);
            if (!shell.LibraryPill.IsVisible || !shell.CollapseSidebar.IsVisible)
                throw new TestFailure("Changing rail width hid the current library or the toggle.");
            await Settled(target);
            if (shell.BrandLabel.IsVisible == wasExpanded)
                throw new TestFailure("The rail toggle did not switch between labels and icons.");
        }

        shell.Width = 1290;
        await Settled(movie);
        if (animated) await VerifyWallFlowAsync(shell);
        await ToggleDuringSelection(shows);
        shell.Width = 892;
        await Settled(shows);
        // A manual choice can show labels even at the narrower window width.
        await ToggleDuringSelection(movie);
        if (!shell.BrandLabel.IsVisible) throw new TestFailure("The narrow library rail could not show labels.");
        await ToggleDuringSelection(shows);
        // Force the two fixture libraries to occupy different scroll positions.
        shell.LibraryScroller.Height = 76;
        await Idle(shell);
        foreach (var target in new[] { movie, shows })
        {
            Fire(target);
            await Until(() => shell.SelectionMotion == null);
            await Idle(shell);
            var top = shell.LibraryPill.TranslatePoint(default, shell.LibraryScroller).Y;
            if (top < -1 || top + shell.LibraryPill.ActualHeight > shell.LibraryScroller.ActualHeight + 1 ||
                Math.Abs(shell.LibraryPill.TranslatePoint(default, target).Y) > 1)
                throw new TestFailure("The selected library and its indicator did not scroll into view together.");
        }
        shell.LibraryScroller.ClearValue(FrameworkElement.HeightProperty);
        await Settled(shows);
        Fire(movie);
        LiquidGlass.SetAppearance(shell, GlassAppearance.Opaque);
        if (shell.SelectionMotion != null) throw new TestFailure("An appearance change left a running selection clock.");
        await Settled(movie);
        foreach (var mode in new[] { GlassAppearance.Lightweight, GlassAppearance.Opaque })
        {
            LiquidGlass.SetAppearance(shell, mode);
            var target = mode == GlassAppearance.Lightweight ? shows : movie;
            Fire(target);
            if (shell.SelectionMotion != null) throw new TestFailure("Static glass animated the library selection.");
            await Settled(target);
        }
        LiquidGlass.SetAppearance(shell, GlassAppearance.Automatic);
        Console.WriteLine("PASS  Library selection, rapid reversals, stable targets, history, compact rail and motion fallbacks.");
    }

    private static async Task VerifyWallFlowAsync(MainWindow shell)
    {
        var panel = shell.Page.Children.OfType<TilePanel>().Single(p => p.IsPosterWall);
        var cards = panel.Children.Cast<Button>().ToArray();
        if (cards.Length < 7) throw new TestFailure("Poster row wrap needs at least seven test items.");
        var baseline = panel.DisplayedWall;
        double error = 0;
        foreach (var key in new[] { "closing", "opening" })
        {
            if (_captures != null) await CaptureAsync(shell, $"wall-{key}-00", 270);
            Fire(shell.CollapseSidebar);
            var clock = shell.SidebarMotion!;
            var controller = clock.Controller!;
            controller.Pause();
            await Until(() => clock.IsPaused && clock.CurrentTime.HasValue);
            var duration = clock.Timeline.Duration.TimeSpan;
            int frames = _captures != null ? (int)Math.Round(duration.TotalSeconds * 60) : 8;
            for (int i = 1; i < frames; i++)
            {
                controller.SeekAlignedToLastTick(duration * (i / (double)frames), TimeSeekOrigin.BeginTime);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                shell.UpdateLayout();
                if (panel.Clip is not RectangleGeometry clip) throw new TestFailure("Moving wall is not clipped.");
                var left = panel.TranslatePoint(default, shell).X;
                error = Math.Max(error, Math.Abs(left + clip.Bounds.Width + shell.PageGutter - shell.ActualWidth));
                var row = panel.DisplayedWall;
                if (row.Span / row.Cell is < 4.99 or > 6.01)
                    throw new TestFailure($"Unexpected column transition {row}.");
                for (int j = 0; j < 5; j++)
                {
                    var box = cards[j].TransformToAncestor(panel).TransformBounds(new Rect(cards[j].RenderSize));
                    error = Math.Max(error, Math.Abs(box.X - j * row.Cell));
                    error = Math.Max(error, Math.Abs(box.Width + 16 - row.Cell));
                }
                if (_captures != null) await CaptureAsync(shell, $"wall-{key}-{i:D2}", 0);
            }
            controller.Resume();
            await Until(() => shell.SidebarMotion == null);
            await Idle(shell);
            if (!panel.Children.Cast<Button>().SequenceEqual(cards) || panel.Clip != null ||
                cards.Any(button => !button.RenderTransform.Value.IsIdentity))
                throw new TestFailure("Moving the poster wall replaced a card or left a stale transform.");
            if (_captures != null) await CaptureAsync(shell, $"wall-{key}-end", 0);
        }
        if (error > 1.25 || baseline != panel.DisplayedWall) throw new TestFailure($"Moving poster wall drift {error:F2} DIP.");
        if (cards.Length >= 40)
        {
            // At this position a naive reflow moves the visible row by more than
            // its height. The same film should remain near the middle in both layouts.
            var center = cards[32];
            Point At() => center.TranslatePoint(new Point(center.ActualWidth / 2, center.ActualHeight / 2), shell.Scroller);
            double height = shell.Scroller.ActualHeight;
            shell.Scroller.ScrollToVerticalOffset(At().Y - height / 2);
            await Idle(shell);
            var before = At();
            for (int i = 0; i < 2; i++)
            {
                Fire(shell.CollapseSidebar);
                await Until(() => shell.SidebarMotion == null);
                await Idle(shell);
                if (Math.Abs(At().Y - before.Y) > 36 || At().X < 0 || At().X > shell.ActualWidth)
                    throw new TestFailure($"Deep poster row moved out of sight: {before} → {At()}.");
            }
            Fire(shell.CollapseSidebar);
            var closing = shell.SidebarMotion!;
            closing.Controller!.Pause();
            await Until(() => closing.IsPaused && closing.CurrentTime.HasValue);
            closing.Controller.SeekAlignedToLastTick(closing.Timeline.Duration.TimeSpan * .29, TimeSeekOrigin.BeginTime);
            await Idle(shell);
            var midpoint = At();
            Fire(shell.CollapseSidebar);
            var opening = shell.SidebarMotion!;
            opening.Controller!.Pause();
            await Until(() => opening.IsPaused && opening.CurrentTime.HasValue);
            opening.Controller.SeekAlignedToLastTick(TimeSpan.Zero, TimeSeekOrigin.BeginTime);
            await Idle(shell);
            if ((At() - midpoint).Length > 1.25)
                throw new TestFailure($"Deep poster reversal lost its displayed origin: {midpoint} → {At()}.");
            opening.Controller.Resume();
            await Until(() => shell.SidebarMotion == null);
            await Idle(shell);
            if ((At() - before).Length > 1.25)
                throw new TestFailure($"Deep poster reversal lost its initial anchor: {before} → {At()}.");
            Console.WriteLine($"  Deep reflow · {cards.Length} films · anchored poster round-trip delta {(At() - before).Length:F2} DIP.");
            shell.Scroller.ScrollToTop();
            await Idle(shell);
        }
        Console.WriteLine($"PASS  Poster column changes, stable cards, clean clips and right-edge drift {error:F2} DIP.");
    }

    private static void VerifyFeaturedPicks()
    {
        var complete = new MediaItem { Id = "film", Overview = "Overview", BackdropImageTags = ["film"], CommunityRating = 7 };
        var noSummary = new MediaItem { Id = "series", BackdropImageTags = ["series"], CommunityRating = 9 };
        var poster = new MediaItem { Id = "poster", ImageTags = new() { ["Primary"] = "poster" } };
        var picks = MainWindow.FeaturedPicks([complete], [noSummary], [complete]);
        if (!picks.SequenceEqual([complete, noSummary]))
            throw new TestFailure("One overview suppressed a second available backdrop or duplicated a resume item.");
        if (!MainWindow.FeaturedPicks([complete, poster], [], [complete]).SequenceEqual([complete, poster]) ||
            !MainWindow.FeaturedPicks([complete], [], [complete]).SequenceEqual([complete]))
            throw new TestFailure("The carousel failed to use a spare poster or repeated the only real recommendation.");
        var old = new MediaItem { Type = "Series", Id = "old", BackdropImageTags = ["old"] };
        var seen = new MediaItem { Type = "Movie", Id = "seen", BackdropImageTags = ["seen"], UserData = new() { Played = true } };
        var day = new DateOnly(2026, 12, 31);
        if (!MainWindow.DailyPicks([seen, old, old], new(day, false, ["seen"]), day, true).SequenceEqual([old]) ||
            !MainWindow.DailyPicks([old, seen], new(day, false, ["removed", "seen"]), day, false).SequenceEqual([seen]))
            throw new TestFailure("Recommendations ignored changed filters, duplicates or inaccessible media.");
    }

    private static async Task VerifyCarouselAsync(MainWindow shell, LibraryHandler handler, LibrarySource profile, string root)
    {
        VerifyFeaturedPicks();
        var page = shell.Page;
        var carousel = Descendants<FeaturedCarousel>(page).Single();
        var first = page.FeaturedId;
        if (first != "Movie-1" || carousel.RotationPending)
            throw new TestFailure("An inactive window began rotating artwork.");
        await Until(() => carousel.CurrentCover is BitmapSource);
        var original = FindButtons(carousel, "查看详情").Single();
        if (!page.CanRestoreFocus(original, shell))
            throw new TestFailure("A visible carousel button could not regain focus.");
        var actionSlot = original.TranslatePoint(default, shell);
        var play = FindButtons(carousel, "播放").Single();
        var playSlot = play.TranslatePoint(default, shell);
        void FixedActions()
        {
            shell.UpdateLayout();
            if (FindButtons(carousel, "查看详情").Single() != original || !original.IsEnabled ||
                AutomationProperties.GetHelpText(original) != "返航窗口" ||
                (original.TranslatePoint(default, shell) - actionSlot).Length > .1 ||
                (play.TranslatePoint(default, shell) - playSlot).Length > .1)
                throw new TestFailure("Changing recommendations moved or replaced an action or left a stale target.");
        }

        var pager = carousel.Children.OfType<LiquidGlass>().Single();
        if (Descendants<Button>(pager).Count() != 8 || !FindButtons(pager, "上一个推荐").Any() ||
            !FindButtons(pager, "下一个推荐").Any() || Descendants<Button>(pager).Any(button =>
                AutomationProperties.GetName(button) is "暂停自动轮播" or "继续自动轮播"))
            throw new TestFailure("Only previous, six recommendation targets and next should remain in the pager.");

        // Activate only the scheduler. Reduced motion skips the animation, not the six-second change.
        carousel.SetForeground(true);
        if (!carousel.RotationPending) throw new TestFailure("Missing automatic rotation.");
        carousel.SetForeground(false);
        if (carousel.RotationPending) throw new TestFailure("An inactive window retained its rotation timer.");
        carousel.SetForeground(true);
        shell.Scroller.ScrollToVerticalOffset(carousel.ActualHeight + 20);
        await Idle(shell);
        if (carousel.RotationPending) throw new TestFailure("Offscreen recommendations continued rotating.");
        if (page.CanRestoreFocus(original, shell))
            throw new TestFailure("Restoring keyboard focus would scroll back to the hidden hero.");
        shell.Scroller.ScrollToHome();
        await Idle(shell);
        // An unavailable backdrop should not replace a working one with a blank frame.
        handler.BeforeReply = (path, _) => path.Contains("/Movie-2/Images/Backdrop", StringComparison.Ordinal)
            ? Task.FromException(new HttpRequestException("Unavailable backdrop")) : Task.CompletedTask;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        // Passing over the pager and nudging the visible page must not restart the interval.
        await Task.Delay(2000);
        pager.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.MouseEnterEvent });
        shell.Scroller.ScrollToVerticalOffset(20);
        await Idle(shell);
        if (!carousel.RotationPending || shell.Scroller.VerticalOffset <= 0)
            throw new TestFailure("The visible carousel stopped after a small scroll.");
        shell.Scroller.ScrollToHome();
        await Idle(shell);
        await Until(() => page.FeaturedId != first);
        pager.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.MouseLeaveEvent });
        double elapsed = watch.Elapsed.TotalSeconds;
        FixedActions();
        for (int i = 0; i < 7; i++)
        {
            await Task.Delay(80);
            FixedActions();
        }
        if (elapsed is < 5.5 or >= 7.5)
            throw new TestFailure($"Expected a six-second rotation, observed {elapsed:F2}s.");
        if (page.FeaturedId != "Movie-4" ||
            !Text(carousel, "返航窗口") || Text(carousel, "潮汐以外") ||
            Descendants<BackdropImage>(carousel).Count(i => i.Source is BitmapSource) != 1)
            throw new TestFailure("Auto-advance left stale metadata, art or the previous hero.");

        // A late response must not overwrite a more recent selection.
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fetching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.BeforeReply = (path, ct) =>
        {
            if (!path.Contains("/Movie-5/Images/Backdrop", StringComparison.Ordinal)) return Task.CompletedTask;
            fetching.TrySetResult();
            return blocked.Task.WaitAsync(ct);
        };
        await ClickAsync(shell, "下一个推荐");
        await fetching.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (page.FeaturedId != "Movie-4") throw new TestFailure("A pending cover replaced a working one.");
        await ClickAsync(shell, "下一个推荐");
        await Until(() => page.FeaturedId == "Movie-6");
        blocked.SetResult();
        handler.BeforeReply = null;
        await Task.Delay(660);
        if (!Text(carousel, "巡航日记 · 06") || page.FeaturedId != "Movie-6")
            throw new TestFailure("A late response replaced a subsequent recommendation.");
        if (!carousel.RotationPending) throw new TestFailure("Manual selection disabled automatic rotation.");
        var pending = (Border)FindButtons(carousel, "推荐 6，巡航日记 · 07").Single().Content;
        var idleColor = ((SolidColorBrush)pending.Background).Color;
        var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.BeforeReply = (path, ct) =>
        {
            if (!path.Contains("/Movie-7/Images/Backdrop", StringComparison.Ordinal)) return Task.CompletedTask;
            ct.Register(() => cancelled.TrySetResult());
            started.TrySetResult();
            return slow.Task.WaitAsync(ct);
        };
        await ClickAsync(shell, "下一个推荐");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (((SolidColorBrush)pending.Background).Color == idleColor)
            throw new TestFailure("A pending cover did not mark its target.");
        // The library window hides during playback but the page remains mounted.
        shell.Hide();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (carousel.RotationPending) throw new TestFailure("A hidden library kept rotating.");
        carousel.SetForeground(false);
        shell.Show();
        await Idle(shell);
        if (page.FeaturedId != "Movie-6" || ((SolidColorBrush)pending.Background).Color != idleColor ||
            carousel.RotationPending || !carousel.IsLoaded)
            throw new TestFailure("A hidden library kept an active carousel request.");
        started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await ClickAsync(shell, "下一个推荐");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await ClickAsync(shell, "查看详情");
        if (carousel.RotationPending || carousel.IsLoaded)
            throw new TestFailure("The cached carousel kept a live timer.");
        slow.TrySetResult();
        handler.BeforeReply = null;
        await InvokeAsync(shell, shell.BackButton);
        if (shell.Page != page || page.FeaturedId != "Movie-6" || !carousel.IsLoaded ||
            ((SolidColorBrush)pending.Background).Color != idleColor || carousel.RotationPending)
            throw new TestFailure("A cached page lost its slide or retained a cancelled selection.");
        carousel.SetForeground(true);
        await Until(() => page.FeaturedId != "Movie-6");
        if (page.FeaturedId != "Movie-7" || !carousel.RotationPending)
            throw new TestFailure("Automatic rotation failed to continue after restoring the cached page.");
        carousel.SetForeground(false);

        string[] Batch() => Descendants<Button>(Descendants<FeaturedCarousel>(shell.Page).Single())
            .Where(b => b.IsVisible && AutomationProperties.GetName(b).StartsWith("推荐 ", StringComparison.Ordinal))
            .Select(b => b.ToolTip as string ?? throw new TestFailure("Missing recommendation tooltip.")).ToArray();
        var firstBatch = Batch();
        await ClickAsync(shell, "下一个推荐");
        await Until(() => page.FeaturedId == first);
        if (!Batch().SequenceEqual(firstBatch)) throw new TestFailure("The carousel replaced today's recommendations.");
        await ClickAsync(shell, "刷新");
        var refreshed = Batch();
        if (refreshed.Length != 6 || !refreshed.SequenceEqual(firstBatch) || handler.RandomQueries != 1 || handler.IdsQueries != 1)
            throw new TestFailure("Explicit refresh did not restore the daily recommendations.");
        var beforeClick = shell.Page.FeaturedId;
        await ClickAsync(shell, $"推荐 2，{refreshed[1]}");
        await Until(() => shell.Page.FeaturedId != beforeClick);
        var beforePlayback = shell.Page;
        var selected = beforePlayback.FeaturedId;
        await shell.RefreshAfterPlaybackAsync();
        await Idle(shell);
        if (shell.Page == beforePlayback || shell.Page.FeaturedId != selected || !Batch().SequenceEqual(refreshed))
            throw new TestFailure("Refreshing playback progress changed the recommendation or its batch.");
        var saved = new SettingsStore(root).Value.ActiveSource?.Recommendations;
        if (saved == null || !saved.Ids.SequenceEqual(new[] { "Movie-1", "Movie-2", "Movie-4", "Movie-5", "Movie-6", "Movie-7" }))
            throw new TestFailure("Daily selection did not survive reloading the profile.");
        profile.Recommendations = saved with { Day = saved.Day.AddDays(-1) };
        await ClickAsync(shell, "刷新");
        if (handler.RandomQueries != 2 || Batch().Intersect(firstBatch).Any() || profile.Recommendations?.Day != saved.Day)
            throw new TestFailure("A new day did not replace yesterday's recommendations.");
        handler.BrokenRecommendations = true;
        await ClickAsync(shell, "刷新");
        handler.BrokenRecommendations = false;
        Require(shell, "最新电影");
        if (Batch().Length != 6) throw new TestFailure("A broken recommendations response disabled the home page.");
        Console.WriteLine($"PASS  Carousel at {elapsed:F2}s, daily selection, refresh, foreground, scroll, stale art, cache and resume.");
    }

    private static void CheckOverlayThumb(MainWindow shell)
    {
        var view = shell.Scroller;
        if (view.Template.FindName("PART_VerticalScrollBar", view) is not ScrollBar bar || !bar.IsVisible)
            throw new TestFailure("Missing overlay scrollbar.");
        var thumb = Descendants<Thumb>(bar).Single();
        // Hit-test from the window, including the transparent title drag area above the viewport.
        foreach (var y in new[] { 8d, thumb.ActualHeight / 2 })
        {
            var point = thumb.TranslatePoint(new Point(thumb.ActualWidth / 2, y), shell);
            if (shell.InputHitTest(point) is not DependencyObject hit || (hit != thumb && !thumb.IsAncestorOf(hit)))
                throw new TestFailure("The title bar or an overlay intercepted the scroll thumb.");
        }
    }

    private static async Task VerifyStableDetailsAsync(MainWindow shell, LibraryHandler handler)
    {
        await InvokeAsync(shell, FindButtons(shell.Page, "查看全部").Last());
        await Until(() => Posters(shell) >= 2);
        foreach (int width in new[] { 1290, 892 })
        {
            shell.Width = width;
            await Idle(shell);
            var season = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var similar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            handler.BeforeReply = (path, ct) =>
                path.EndsWith("/Episodes", StringComparison.Ordinal) ? season.Task.WaitAsync(ct) :
                path.EndsWith("/Similar", StringComparison.Ordinal) ? similar.Task.WaitAsync(ct) : Task.CompletedTask;
            var series = Descendants<Button>(shell.Page).First(b => Descendants<Image>(b).Any());
            Fire(series);
            if (Grid.GetRow(shell.Scroller) != 0 || shell.LibraryBackdrop.IsVisible)
                throw new TestFailure("The header flashed a non-immersive background before loading details.");
            await Until(() => shell.Page.Spotlight is { IsLoaded: true } && Posters(shell) >= 2);
            var header = shell.Page.Spotlight!;
            var title = Descendants<TextBlock>(header).First(t => t.Text == "星环观测站");
            await Task.Delay(310);
            shell.UpdateLayout();
            double titleY = title.TranslatePoint(default, shell).Y;
            var favorite = FindButtons(header, "收藏").Single();
            var favoritePosition = favorite.TranslatePoint(default, shell);
            void CheckFavorite(string stage)
            {
                if (!ReferenceEquals(FindButtons(header, "收藏").Single(), favorite))
                    throw new TestFailure($"The {stage} response replaced the favorite button.");
                var delta = favorite.TranslatePoint(default, shell) - favoritePosition;
                if (Math.Abs(delta.X) > .55 || Math.Abs(delta.Y) > .55)
                    throw new TestFailure($"The {stage} response moved the favorite button by {delta} at {width} DIP.");
            }
            double heroHeight = header.ActualHeight;
            double viewWidth = shell.Scroller.ViewportWidth;
            if (!shell.Busy.IsVisible || shell.Scroller.ScrollableHeight > 0)
                throw new TestFailure("Expected a pending series with only the hero visible.");
            season.SetResult();
            await Until(() => shell.Page.Episodes.HasValue && shell.Page.Episodes.Value.Shelf.IsLoaded);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            shell.UpdateLayout();
            CheckFavorite("season");
            double nextY = title.TranslatePoint(default, shell).Y;
            var row = shell.Page.Episodes!.Value.Shelf;
            double rowY = row.TranslatePoint(default, shell).Y;
            if (!shell.Busy.IsVisible || shell.Scroller.ScrollableHeight > 0)
                throw new TestFailure("Recommendations must arrive after the episode shelf.");
            similar.SetResult();
            await Idle(shell);
            CheckFavorite("recommendations");
            if (shell.Scroller.ScrollableHeight < 1) throw new TestFailure("Test fixture did not force a scrollbar.");
            CheckOverlayThumb(shell);
            double[] jumps = [nextY - titleY, title.TranslatePoint(default, shell).Y - titleY, header.ActualHeight - heroHeight,
                row.TranslatePoint(default, shell).Y - rowY, shell.Scroller.ViewportWidth - viewWidth];
            Console.WriteLine($"  Details {width} DIP · title (season, recommendations), height, row, viewport deltas: " +
                string.Join(", ", jumps.Select(n => n.ToString("F2"))));
            if (jumps.Any(n => Math.Abs(n) > .55))
                throw new TestFailure("Loading a series moved the mounted content.");
            shell.Scroller.ScrollToVerticalOffset(75);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (shell.Scroller.VerticalOffset <= 0 || row.TranslatePoint(default, shell).Y >= rowY)
                throw new TestFailure("Scrolling the detail page is broken.");
            await InvokeAsync(shell, shell.BackButton);
            handler.BeforeReply = null;
        }
        Console.WriteLine("PASS  Delayed episode and recommendation responses, wide and compact, without layout shift.");
    }
}
