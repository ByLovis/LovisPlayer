using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Desktop.Services;
using LovisPlayer.Playback;

namespace LovisPlayer.UiTests;

/// <summary>
/// Hit-test the composed window, then feed local coordinates to the same gesture methods as
/// the WPF mouse handlers. No desktop input, cursor movement or global mouse capture.
/// </summary>
internal static class TransportTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(12);

    internal static async Task RunAsync()
    {
        CheckChapterDrawing();
        var pending = new PendingSeek(50, 1, 4);
        Check(!pending.Settled(new() { Position = 4 }, 1.1) &&
            !pending.Settled(new() { Position = 4.5 }, 1.5) &&
            !pending.Settled(new() { Position = 4, Buffering = true }, 9) &&
            !pending.Settled(new() { Position = 4, RestartCount = 1, Paused = true }, 9.2) &&
            pending.Settled(new() { Position = 50.03, Paused = true }, 10),
            "The playhead accepted an obsolete frame or ignored the new frame.");
        var profile = Directory.CreateTempSubdirectory("LovisPlayer-transport-");
        try
        {
            using var app = new PlayerServices(profile.FullName, new HttpClient(new LibraryHandler()));
            app.Settings.Player = new PlaybackOptions { Mute = true, Skip = SkipMode.Prompt, IntroSeconds = 6 };
            app.Settings.KeepHistory = app.Settings.ReportProgress = false;
            app.Settings.Danmaku.Enabled = true;
            string sample = Path.Combine(AppContext.BaseDirectory, "Assets", "HDR10.mp4");
            var player = new PlayerWindow(app, [new("片头与跳过测试   ·   HDR10", sample)], 0)
            {
                Width = 1290,
                Height = 730,
                Left = -21000,
                Top = -21000,
                WindowStartupLocation = WindowStartupLocation.Manual,
                ShowInTaskbar = false,
                ShowActivated = false
            };
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.Closed += (_, _) => closed.TrySetResult();
            player.Show();
            try
            {
                var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
                var engine = (MpvPlayer)typeof(PlayerWindow).GetProperty("Engine", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(player)!;
                await WaitAsync(() => ui.Timeline.Value > .1 && ui.AcceptSkip.IsVisible, "Missing intro.");
                Click(ui.Toggle);
                await WaitAsync(() => engine.Snapshot.Paused, "Pause did not reach mpv.");
                Check(ui.Danmaku.Count == 0 && ui.Comments.Foreground == Ui.ColorOf("BrandAccent") &&
                    ui.Comments.Background is SolidColorBrush { Color.A: 0 },
                    "Enabled comments must tint only the glyph before any comments load.");
                await CheckLayoutAsync(player, ui);
                await CheckSurfaceAsync(player, ui);

                bool At(double position) => !engine.Snapshot.Seeking && Math.Abs(engine.Snapshot.Position - position) < .12;
                var seek = ui.Timeline;
                seek.MoveTo(seek.ActualWidth - 6);
                await Dispatcher.Yield(DispatcherPriority.Background);
                ui.UpdateLayout();
                double raised = Canvas.GetBottom(ui.HoverBox);
                Click(ui.AcceptSkip);
                await WaitAsync(() => !ui.Skip.IsVisible && At(6), "Skip failed after resizing or moving over the transport.");
                Check(Canvas.GetBottom(ui.HoverBox) < raised, "The stationary preview did not return after skipping.");
                seek.CancelGesture();
                var volume = ui.Volume;
                double X(double seconds) => 6 + (seek.ActualWidth - 12) * seconds / seek.Maximum;
                double V(double percent) => 6 + (volume.ActualWidth - 12) * percent / 100;
                var values = new List<double>();
                seek.ValueChanged += (_, e) => values.Add(e.NewValue);
                seek.BeginGesture(X(11));
                seek.EndGesture(X(11));
                Check(Math.Abs(seek.Value - 11) < .01, "The press was not retained on release.");
                await WaitAsync(() => At(11), "A click away from the thumb did not seek.");
                Check(!ui.Message.IsVisible && ui.Position.Text.Contains("00:11", StringComparison.Ordinal),
                    "Seek time belongs on the bottom rail only.");
                await Task.Delay(350);
                Check(values.All(v => Math.Abs(v - 11) < .12), "A stale frame reset the slider after clicking.");
                seek.BeginGesture(X(3));
                seek.MoveTo(X(12));
                await Task.Delay(300);
                Check(At(11) && Math.Abs(seek.Value - 12) < .01 && ui.SeekTip.IsVisible,
                    "Preview sought before release or was overwritten by the clock.");
                // A final move can be routed before the corresponding mouse-up. The
                // logical button state is already released on an idle input device.
                seek.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
                {
                    RoutedEvent = Mouse.PreviewMouseMoveEvent
                });
                Check(seek.IsScrubbing, "The last move discarded a gesture before mouse-up.");
                seek.EndGesture(X(9));
                await WaitAsync(() => At(9), "The drag committed the wrong position.");
                for (int i = 1; i <= 6; i++)
                {
                    seek.BeginGesture(X(i * 2));
                    seek.EndGesture(X(i * 2));
                }
                await WaitAsync(() => At(12), "Rapid seeks lost the last target.");
                seek.BeginGesture(X(2));
                seek.CancelGesture();
                await WaitAsync(() => Math.Abs(seek.Value - 12) < .12 && !ui.SeekTip.IsVisible, "Capture loss committed an abandoned seek.");
                volume.BeginGesture(V(19));
                await WaitAsync(() => Math.Abs(engine.Snapshot.Volume - 19) < .6 && !engine.Snapshot.Muted, "Volume click was ignored.");
                for (int i = 20; i < 82; i++) volume.MoveTo(V(i));
                await Task.Delay(280);
                Check(Math.Abs(volume.Value - 81) < .1 && volume.IsScrubbing, "Volume reset during drag.");
                volume.EndGesture(V(43));
                await WaitAsync(() => Math.Abs(engine.Snapshot.Volume - 43) < .6, "Volume did not follow the final pointer location.");
                await Task.Delay(250);
                Check(Math.Abs(volume.Value - 43) < .6 && !volume.IsScrubbing && engine.Snapshot.Paused,
                    "The last drag did not persist or resumed the movie.");
                seek.BeginGesture(X(15.4));
                seek.EndGesture(X(15.4));
                await WaitAsync(() => At(15.4), "Could not seek to the last second.");
                Click(ui.Toggle);
                await WaitAsync(() => !engine.Snapshot.Paused, "Could not resume the last second.");
                seek.BeginGesture(X(4));
                await Task.Delay(920);
                Check(!closed.Task.IsCompleted && engine.Snapshot.Paused && seek.IsScrubbing,
                    "An unfinished drag advanced past the end of the movie.");
                seek.EndGesture(X(5));
                await WaitAsync(() => !engine.Snapshot.Paused && engine.Snapshot.Position is > 5 and < 6,
                    "Scrubbing near EOF failed to resume the same movie.");
                await CheckRecoveryAsync(player, ui, sample, profile.FullName);
                Console.WriteLine("PASS  Transport gaps, skip previews, compact retry, click, drag, capture loss, rapid seeks and volume.");
            }
            finally
            {
                if (!closed.Task.IsCompleted) player.Close();
                await closed.Task.WaitAsync(Timeout);
            }
        }
        finally { profile.Delete(recursive: true); }
    }

    private static async Task CheckLayoutAsync(PlayerWindow player, PlayerOverlay ui)
    {
        var windows = new[] { (Window)ui, player }.Select(w => (Window: w, w.MinWidth, w.MinHeight)).ToArray();
        foreach (int width in new[] { 352, 438, 525, 570, 615, 720, 860, 1000, 1290, 1536, 1920, 1080 })
        {
            double height = Math.Max(214, Math.Round(width * 9d / 16));
            // WPF otherwise clamps offscreen HWNDs to the virtual desktop on small or
            // high-DPI displays. Apply the minimum only to oversized test cases.
            foreach (var (window, minWidth, minHeight) in windows)
            {
                window.MinWidth = width > SystemParameters.MaximumWindowTrackWidth ? width : minWidth;
                window.MinHeight = height > SystemParameters.MaximumWindowTrackHeight ? height : minHeight;
            }
            player.Width = width;
            player.Height = height;
            try
            {
                await WaitAsync(() => Math.Abs(player.ActualWidth - width) <= 1 && Math.Abs(player.ActualHeight - height) <= 1 &&
                    Math.Abs(ui.ActualWidth - player.ActualWidth) <= 1 && Math.Abs(ui.ActualHeight - player.ActualHeight) <= 1,
                    "Video and overlay sizes diverged.");
            }
            catch (TimeoutException ex)
            {
                throw new TimeoutException($"{ex.Message} Requested {width} × {height}, owner {player.RenderSize}, " +
                    $"overlay {ui.RenderSize}, desktop {SystemParameters.VirtualScreenWidth} × {SystemParameters.VirtualScreenHeight}, " +
                    $"track {SystemParameters.MaximumWindowTrackWidth} × {SystemParameters.MaximumWindowTrackHeight}, " +
                    $"scale {VisualTreeHelper.GetDpi(player).DpiScaleX:P0}.", ex);
            }
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            ui.UpdateLayout();
            ResizeTests.CheckPlacement(player, ui, width, height);
            CheckTransportGroups(ui);
            if (width == 352)
                Check(ui.FormatBadges.IsVisible && ui.BadgeSlot.ActualWidth > 20, "No startup label in compact mode.");
            if (ui.FormatBadges.IsVisible)
            {
                Check(!Bounds(ui.BadgeSlot).IntersectsWith(Bounds(ui.Skip)),
                    $"Format badges overlap skip at width {width}.");
                Check(Bounds(ui.BadgeSlot).Top > Bounds(ui.TitleArea).Bottom, "Format badges overlap the title bar.");
            }
            var volume = Bounds(ui.VolumeGroup);
            double next = Bounds(ui.MediaGroup.IsVisible ? ui.MediaGroup : ui.ScreenGroup).Left;
            var gap = new Point((volume.Right + next) / 2, volume.Top + volume.Height / 2);
            var surface = ui.InputHitTest(gap);
            Check(surface == ui.Surface, $"The gap between controls blocked video gestures at {width}.");
            if (width == 1290)
            {
                Check(!ui.PanelLight.IsHitTestVisible && ui.PanelLight.Children.Count == 0,
                    "The HUD must not draw a pointer light on the video.");
                if (LiquidGlass.CanIlluminate(ui.PanelLight))
                {
                    Border Highlight(LiquidGlass glass) => (Border)((Grid)VisualTreeHelper.GetChild(glass, 0)).Children[^1];
                    var playback = Bounds(ui.PlaybackGroup);
                    var between = new Point((playback.Right + volume.Left) / 2, gap.Y);
                    ui.PanelLight.Track(between);
                    await WaitAsync(() => Highlight(ui.PlaybackGroup).Opacity > .9 && Highlight(ui.VolumeGroup).Opacity > .9,
                        "The pointer between playback and volume did not light both adjacent panes.");
                    Check(ui.InputHitTest(between) == ui.Surface, "A local reflection blocked the video.");
                    ui.PanelLight.Track(new Point(0, 0));
                    ui.PanelLight.Extinguish(immediate: true);
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    Check(Highlight(ui.PlaybackGroup).Opacity == 0 && Highlight(ui.VolumeGroup).Opacity == 0,
                        "A cancelled reflection reappeared after leaving the window.");
                }
                surface!.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Right)
                { RoutedEvent = UIElement.MouseRightButtonUpEvent });
                Check(ui.Drawer.IsVisible, "Right-clicking between the controls did not open playback settings.");
                Click(ui.CloseDrawer);
            }

            if (width is 352 or 438 or 720 or 860 or 1290 or 1920) await CheckDrawerAsync(ui, width);
            if (width is 352 or 438 or 570 or 1000)
            {
                var back = Bounds(ui.GoBack);
                var title = Bounds(ui.NameLabel);
                ui.SetNetworkSpeed("1023.9 MB/s");
                ui.UpdateLayout();
                Check(Bounds(ui.GoBack) == back && Bounds(ui.NameLabel) == title, "Network label displaced the return key.");
                foreach (double x in new[] { 6, ui.Timeline.ActualWidth - 6 })
                {
                    player.Scrub(x);
                    ui.HoverTime.Text = "00:06  ·  第一章 启程和最后一次观测任务";
                    await Dispatcher.Yield(DispatcherPriority.Background);
                    ui.UpdateLayout();
                    var badge = Bounds(ui.NetworkBadge);
                    Check(ui.SeekTip.IsVisible && !badge.IntersectsWith(Bounds(ui.HoverBox)) &&
                        !badge.IntersectsWith(Bounds(ui.Skip)) && !Bounds(ui.HoverBox).IntersectsWith(Bounds(ui.Skip)),
                        $"Network badge, skip and preview collided at {width}.");
                }
                ui.Timeline.CancelGesture();
                ui.SetNetworkSpeed(null);
                ui.UpdateLayout();
            }

            // Hover without pressing: the skip prompt must stay available and neither
            // the time preview nor its container should intercept a click on it.
            ui.Timeline.MoveTo(6);
            ui.Timeline.MoveTo(ui.Timeline.ActualWidth - 6);
            await Dispatcher.Yield(DispatcherPriority.Background);
            ui.UpdateLayout();
            Check(ui.PreviewShift.X > ui.Timeline.ActualWidth * .22, "A superseded hover won the input queue.");
            var hint = Bounds(ui.HoverBox);
            Check(ui.SeekTip.IsVisible && hint.Width > 0 && hint.Top >= 0 && !hint.IntersectsWith(Bounds(ui.Skip)),
                $"The rightmost time preview overlaps the skip prompt at {width}.");
            foreach (var button in new[] { ui.AcceptSkip, ui.DismissSkip, ui.Toggle, ui.Sound, ui.OptionsButton, ui.Full, ui.GoBack, ui.Exit })
            {
                Check(button.IsVisible, $"{button.Name} missing at width {width}.");
                foreach (double x in new[] { .21, .5, .82 }) Hit(ui, button, x);
            }
            ui.Timeline.CancelGesture();
            foreach (var button in new[] { ui.Previous, ui.Next, ui.Rate, ui.Audio, ui.Subtitle, ui.Comments, ui.Chapters, ui.Queue })
                if (button.IsVisible && button.IsEnabled) Hit(ui, button, .5);
            foreach (var slider in new[] { ui.Volume, ui.Timeline })
            {
                if (!slider.IsVisible) continue;
                foreach (double x in new[] { .06, .42, .95 }) Hit(ui, slider, x);
            }
            Check(ui.Skip.TranslatePoint(new Point(0, ui.Skip.ActualHeight), ui).Y <
                ui.Timeline.TranslatePoint(new Point(), ui).Y, "Skip overlays the seek rail.");
            if (width is 1920 or 1290 or 720 or 438 or 352) await Program.CaptureAsync(ui, $"controls-{width}");
        }

        Rect Bounds(FrameworkElement element) => new(element.TranslatePoint(new Point(), ui), element.RenderSize);
    }

    private static async Task CheckDrawerAsync(PlayerOverlay ui, int width)
    {
        Rect Bounds(FrameworkElement element) => new(element.TranslatePoint(new Point(), ui), element.RenderSize);

        var timeline = Bounds(ui.Timeline);
        var controls = ui.ToolGroups.Children.OfType<FrameworkElement>().Where(c => c.IsVisible)
            .Append(ui.Timeline).Append(ui.Toggle).Append(ui.Full).ToDictionary(c => c, Bounds);
        double position = ui.Timeline.Value;
        if (width == 1290)
        {
            ui.Timeline.BeginGesture(ui.Timeline.ActualWidth * .7);
            await Dispatcher.Yield(DispatcherPriority.Background);
            Check(ui.Timeline.IsScrubbing && ui.SeekTip.IsVisible, "The drawer test did not start a seek preview.");
        }

        Click(ui.OptionsButton);
        Check(Math.Abs(ui.Timeline.Value - position) < .12, "Opening a drawer left an uncommitted seek on the rail.");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        ui.UpdateLayout();
        Point nearEdge = new(timeline.Right + 7, timeline.Top - 40);
        if (ui.Drawer.RenderTransform is TranslateTransform)
            Check(ui.Danmaku.Clip?.FillContains(nearEdge) == false, $"Comments leaked behind the moving drawer at {width}.");
        await WaitAsync(() => ui.Drawer.IsVisible && ui.Drawer.RenderTransform is not TranslateTransform,
            "Playback drawer did not settle.");
        ui.UpdateLayout();
        var panel = Bounds(ui.Drawer);
        Check(!ui.Skip.IsVisible && !ui.SeekTip.IsVisible && !ui.Timeline.IsScrubbing,
            $"A hidden action or pending seek survived opening the drawer at {width}.");
        CheckTransportGroups(ui);
        Check(controls.All(pair => pair.Key.IsVisible && Bounds(pair.Key) == pair.Value),
            $"Opening a drawer moved the transport at {width}.");
        Check(Math.Abs(panel.Right - timeline.Right) < 1.5 && timeline.Top - panel.Bottom is >= 7 and <= 14 &&
            panel.Top >= 7 && ui.DrawerScroll.ActualHeight >= 48 && panel.Contains(Bounds(ui.CloseDrawer)),
            $"Misaligned drawer or inaccessible viewport at {width}.");
        var center = new Point(panel.Left + panel.Width / 2, panel.Top + panel.Height / 2);
        Check(ui.Danmaku.Clip is { } clip && !clip.FillContains(center) && clip.FillContains(nearEdge) &&
            clip.FillContains(new Point(center.X, timeline.Top)),
            $"Moving comments crossed the drawer or disappeared outside it at {width}.");
        Hit(ui, ui.CloseDrawer, .5);
        var hdr = ui.DrawerItems.Children.OfType<ComboBox>().First();
        Check(Bounds(hdr).Bottom <= Bounds(ui.DrawerScroll).Bottom + 1,
            $"The first playback option is cut off at {width}.");
        Hit(ui, hdr, .5, .9);
        foreach (double x in new[] { .04, .5, .96 })
            foreach (double y in new[] { .08, .45, .92 }) Hit(ui, ui.Drawer, x, y);
        var actions = ui.DrawerItems.Children.OfType<Button>().ToArray();
        Check(actions.Length != 0 && actions.All(b => b.ToolTip == null && !string.IsNullOrEmpty(AutomationProperties.GetName(b))),
            "Drawer labels must remain accessible without duplicate hover tips.");
        foreach (var button in new[] { ui.Toggle, ui.OptionsButton, ui.Full, ui.Sound })
        {
            Check(button.IsVisible, $"{button.Name} missing below the drawer at {width}.");
            Hit(ui, button, .5);
        }
        if (width >= 720)
        {
            Check(ui.WindowActions.IsVisible && Bounds(ui.TitleArea).Bottom < panel.Top,
                $"The drawer covers an active title button at {width}.");
            Hit(ui, ui.GoBack, .5);
            Hit(ui, ui.Exit, .5);
        }
        Hit(ui, ui.Timeline, .95);
        if (width is 352 or 438 or 860 or 1290) await Program.CaptureAsync(ui, $"drawer-{width}");
        ui.Timeline.MoveTo(ui.Timeline.ActualWidth - 6);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        ui.UpdateLayout();
        Check(!ui.SeekTip.IsVisible || !Bounds(ui.HoverBox).IntersectsWith(panel),
            $"The drawer covered the seek preview at {width}.");
        if (width == 1290) ui.Timeline.BeginGesture(ui.Timeline.ActualWidth * .3);
        Click(ui.CloseDrawer);
        ui.UpdateLayout();
        Check(!ui.Drawer.IsVisible && !ui.Timeline.IsScrubbing && !ui.SeekTip.IsVisible &&
            ui.HudChrome.IsVisible && ui.Exit.IsVisible && ui.AcceptSkip.IsVisible &&
            ui.Danmaku.Clip == null && Bounds(ui.Timeline) == timeline &&
            Math.Abs(ui.Timeline.Value - position) < .12, $"Drawer close did not restore playback at {width}.");
        Hit(ui, ui.Exit, .5);
    }

    private static async Task CheckSurfaceAsync(PlayerWindow player, PlayerOverlay ui)
    {
        Point Center(FrameworkElement element) =>
            element.TranslatePoint(new Point(element.ActualWidth / 2, element.ActualHeight / 2), ui);
        var video = Center(ui.Surface);
        var title = Center(ui.TitleArea);
        var bottom = new Point((Center(ui.VolumeGroup).X + Center(ui.MediaGroup).X) / 2, Center(ui.VolumeGroup).Y);
        var shift = new Vector(18, 3);
        Check(!player.EndSurfacePress(video) && !player.BeginSurfaceDrag(video + shift),
            "An orphaned mouse-up or move started a gesture.");
        foreach (var button in new FrameworkElement[] { ui.Toggle, ui.Sound, ui.Exit, ui.Timeline, ui.Volume, ui.OptionsButton })
        {
            Check(!player.BeginSurfacePress(Center(button), 1) && !player.BeginSurfaceDrag(video + shift) &&
                !player.EndSurfacePress(video), $"{button.Name} leaked its gesture into the video.");
        }

        foreach (var point in new[] { title, new Point(12, 8), bottom, Center(ui.Position),
            new Point(ui.ActualWidth / 2, ui.ActualHeight - 10),
            new Point(ui.ActualWidth / 2, ui.ActualHeight - ui.TransportShade.Height + 8) })
        {
            Check(player.BeginSurfacePress(point, 1) && player.EndSurfacePress(point),
                $"The empty area at {point} did not accept a drag start.");
            await Task.Delay(PlayerWindow.DoubleClickWindow + TimeSpan.FromMilliseconds(90));
            Check(player.State.Paused, $"The empty area at {point} toggled playback.");
            Check(player.BeginSurfacePress(point, 1) && !player.BeginSurfaceDrag(point + new Vector(1, 1)) &&
                player.BeginSurfaceDrag(point + shift) && !player.EndSurfacePress(video), $"Could not drag from {point}.");
        }

        Click(ui.OptionsButton);
        ui.UpdateLayout();
        Check(!player.BeginSurfacePress(Center(ui.Drawer), 1) && !player.BeginSurfaceDrag(video + shift),
            "A drawer action entered window-drag mode.");
        Check(player.BeginSurfacePress(video, 1) && !ui.Drawer.IsVisible, "A click outside the drawer did not dismiss it.");
        player.EndSurfacePress(video);
        await Task.Delay(PlayerWindow.DoubleClickWindow + TimeSpan.FromMilliseconds(90));
        Check(player.State.Paused, "Dismissing a drawer also toggled playback.");

        // Only a same-region, stationary press and release can toggle playback.
        Check(player.BeginSurfacePress(video, 1) && player.BeginSurfaceDrag(video + shift) &&
            !player.EndSurfacePress(video), "A video drag scheduled a click.");
        player.BeginSurfacePress(video, 1);
        player.EndSurfacePress(bottom);
        await Task.Delay(PlayerWindow.DoubleClickWindow + TimeSpan.FromMilliseconds(90));
        Check(player.State.Paused, "Releasing over the controls toggled playback.");
        Console.WriteLine("PASS  Draggable title and controls, isolated gestures and drawer dismissal without pausing.");
    }

    private static async Task CheckRecoveryAsync(PlayerWindow player, PlayerOverlay ui, string sample, string folder)
    {
        player.Width = 352;
        player.Height = 214;
        string missing = Path.Combine(folder, "retry.mp4");
        player.OpenAdditional([missing]);
        await WaitAsync(() => ui.ErrorButtons.IsVisible && ui.ActualWidth < 360 && ui.ActualHeight < 220,
            "Could not enter the compact error state.");
        foreach (int lines in new[] { 2, 8 })
        {
            // Deterministic wrapping independent of mpv's localized error string.
            ui.StatusText.Text = string.Join("\n", Enumerable.Repeat("连接提前中断，请重试。", lines));
            ui.UpdateLayout();
            foreach (var action in new[] { ui.Retry, ui.CancelPlayback })
                foreach (double y in new[] { .2, .5, .8 }) Hit(ui, action, .5, y);
        }
        File.Copy(sample, missing);
        Click(ui.Retry);
        await WaitAsync(() => !ui.Status.IsVisible && ui.Timeline.IsEnabled && ui.Timeline.Value > .1,
            "Retry did not recover the repaired local file.");
        Check(Panel.GetZIndex(ui.HudChrome) == 0, "The recovery layer still covers playback controls.");
    }

    private static void Hit(PlayerOverlay ui, FrameworkElement element, double x, double y = .5)
    {
        Point point = element.TranslatePoint(new Point(element.ActualWidth * x, element.ActualHeight * y), ui);
        var hit = ui.InputHitTest(point) as DependencyObject;
        Check(hit != null && (hit == element || element.IsAncestorOf(hit)),
            $"{element.Name} obstructed at {ui.ActualWidth} by {hit?.GetType().Name ?? "nothing"}.");
    }

    private static void CheckChapterDrawing()
    {
        const int height = 32;
        var rail = new TimelineMarks();
        var chapters = Enumerable.Range(1, 255).Select(i => new PlaybackChapter(i, i.ToString())).ToArray();
        rail.Update(chapters, 500, new SkipCue(20, 31, false), new SkipCue(498, 500, true));
        foreach (int width in new[] { 1460, 380, 920 })
        {
            rail.Measure(new Size(width, height));
            rail.Arrange(new Rect(0, 0, width, height));
            var drawing = VisualTreeHelper.GetDrawing(rail);
            Check(VisualTreeHelper.GetChildrenCount(rail) == 0 && drawing?.Children.Count == 254,
                "A chapter was missing or created a separate layout control.");
            var marks = drawing!.Children;
            Check(Math.Abs(marks[124].Bounds.Left - width * .25) < .01 &&
                Math.Abs(marks[251].Bounds.Left - width * .04) < .01 &&
                Math.Abs(marks[253].Bounds.Right - width) < .01,
                "The chapter or skip strip drifted during a resize.");
            Check(marks[124].Bounds.Top == height / 2 - 3 && marks[124].Bounds.Height == 6 &&
                marks.Skip(250).All(mark => mark.Bounds.Top > marks[124].Bounds.Bottom && mark.Bounds.Bottom <= height),
                "The skip strip overlaps the played range or is clipped.");
        }
        rail.Update([], 0, null, null);
        rail.Measure(new Size(920, height));
        rail.Arrange(new Rect(0, 0, 920, height));
        Check(VisualTreeHelper.GetDrawing(rail)?.Children.Count is null or 0, "Timeline marks leaked across loads.");
        Console.WriteLine("PASS  250 chapters and two skip bars, three widths, no child controls and clean reset.");
    }

    internal static void CheckTransportGroups(PlayerOverlay ui)
    {
        Rect Bounds(FrameworkElement element) => new(element.TranslatePoint(new Point(), ui), element.RenderSize);
        var rail = Bounds(ui.Timeline);
        bool tiny = ui.ActualWidth < 520 || ui.ActualHeight < 300;
        Check(ui.Bottom.GetType() == typeof(Grid) && ui.Bottom.Background == null &&
            ui.TransportShade.IsVisible && !ui.TransportShade.IsHitTestVisible && ui.TransportShade.Background is LinearGradientBrush,
            "The floating controls must have an unpainted parent and a separate, non-interactive gradient.");
        Check(rail.Height >= 31 && rail.Width >= 300 && rail.Width <= 1461 &&
            Math.Abs(rail.Left + rail.Right - ui.ActualWidth) < 3 && (ui.ActualWidth < 1510 || rail.Width >= 1459),
            $"Unexpected seek hit area {rail} at {ui.ActualWidth} DIP.");
        var groups = ui.ToolGroups.Children.OfType<LiquidGlass>().Where(g => g.IsVisible).ToArray();
        Check(groups.Length == (tiny && ui.ActualWidth < 580 ? 3 : 4) &&
            ui.PlaybackGroup.IsAncestorOf(ui.Toggle) && ui.VolumeGroup.IsAncestorOf(ui.Volume) &&
            ui.MediaGroup.IsAncestorOf(ui.Rate) && ui.ScreenGroup.IsAncestorOf(ui.Full) && ui.Position.ActualWidth >= 60,
            $"Missing transport group or clipped playback time at {ui.ActualWidth} DIP.");
        double previous = rail.Left - 6;
        foreach (var group in groups)
        {
            var area = Bounds(group);
            Check(group.Kind == GlassKind.Transport && group.Radius == 12 && group.IsConnected && !group.IsRefracting &&
                area.Width >= 40 && Math.Abs(area.Height - (tiny ? 44 : 48)) <= 1 && area.Top >= rail.Bottom - 1 &&
                area.Left >= previous + 4 && area.Right <= rail.Right + 1 && area.Bottom <= ui.ActualHeight,
                $"Unexpected {group.Name} bounds {area} at {ui.ActualWidth} DIP.");
            previous = area.Right;
        }
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task WaitAsync(Func<bool> condition, string failure)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            if (elapsed.Elapsed > Timeout) throw new TimeoutException(failure);
            await Task.Delay(24);
        }
    }

    private static void Check(bool ok, string failure)
    {
        if (!ok) throw new InvalidOperationException(failure);
    }
}
