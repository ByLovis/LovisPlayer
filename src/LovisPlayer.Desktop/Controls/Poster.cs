using System.Windows.Automation;

namespace LovisPlayer.Desktop.Controls;

internal sealed record Tile(string Title, string Subtitle, Artwork? Art, Action Click, string Fallback = Glyph.Video,
    string Badge = "", string Score = "", double Progress = 0, bool Watched = false, Action? Play = null, Artwork? Logo = null);

internal static class Poster
{
    // Stretch alignment pins overflow to the top-left in WPF. Center the crop when
    // a landscape fallback is used in a poster slot or a portrait fills a thumbnail.
    public static Image Cover() => new()
    {
        Stretch = Stretch.UniformToFill,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center
    };

    public static async Task LoadAsync(Image target, Artwork? art, ArtCache images, CancellationToken token,
        bool memoryOnly = false)
    {
        if (art == null) return;
        try
        {
            var pending = images.GetAsync(art, token, memoryOnly);
            bool animate = !pending.IsCompletedSuccessfully;
            var bitmap = await pending;
            if (token.IsCancellationRequested || bitmap == null) return;
            target.Source = bitmap;
            if (art.VisibleOnly && target.Tag is FrameworkElement placeholder) placeholder.Visibility = Visibility.Hidden;
            if (animate) Fade(target, 200);
        }
        catch (OperationCanceledException) { }
    }

    // Load only the viewport and one nearby row. A long history should not enqueue 200 transfers.
    public static void WhenNearViewport(Image image, Artwork art, ArtCache cache, CancellationToken ct)
    {
        ScrollViewer? scroller = null;
        Window? window = null;
        CancellationTokenSource? reader = null;
        double firstOffset = 0, lastOffset = double.PositiveInfinity;

        void StopWatching()
        {
            if (scroller != null) scroller.ScrollChanged -= Moved;
            if (window != null) window.StateChanged -= WindowChanged;
            image.IsVisibleChanged -= VisibilityChanged;
            scroller = null;
            window = null;
        }

        void WindowChanged(object? sender, EventArgs e) => Check();
        void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) => Check();

        void Unloaded(object sender, RoutedEventArgs args)
        {
            StopWatching();
            CancelReader();
        }

        void CancelReader()
        {
            // Virtualized shelves routinely remove cards from a live page. Relinquish
            // just this reader so a new row never waits behind six obsolete transfers.
            var old = reader;
            reader = null;
            old?.Cancel();
        }

        async Task ReadAsync()
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reader = request;
            try
            {
                // Ignore transient rows that just pass through during a wheel gesture.
                if (art.VisibleOnly)
                {
                    await LoadAsync(image, art, cache, request.Token, memoryOnly: true);
                    if (image.Source != null) return;
                    await Task.Delay(180, request.Token);
                }
                await LoadAsync(image, art, cache, request.Token);
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (reader == request)
                {
                    reader = null;
                    StopWatching();
                    if (image.Source != null || ct.IsCancellationRequested)
                    {
                        image.Loaded -= Loaded;
                        image.Unloaded -= Unloaded;
                    }
                }
            }
        }

        void Moved(object sender, ScrollChangedEventArgs args)
        {
            if (args.OriginalSource != scroller) return;
            // During a smooth scroll the same far-away cards receive an event
            // every frame. Recompute their transforms only near the load band,
            // or when an extent/viewport change could have reflowed the wall.
            if (!art.VisibleOnly && !ct.IsCancellationRequested && args.ExtentHeightChange == 0 && args.ExtentWidthChange == 0 &&
                args.ViewportHeightChange == 0 && args.ViewportWidthChange == 0 &&
                (args.VerticalOffset < firstOffset || args.VerticalOffset > lastOffset)) return;
            Check();
        }

        void Check()
        {
            if (ct.IsCancellationRequested) { StopWatching(); CancelReader(); return; }
            if (art.VisibleOnly)
            {
                // An empty centered Image has zero size. Intersect the actual frame with
                // the viewport, without the overscan used by ordinary library artwork.
                var frame = VisualTreeHelper.GetParent(image) as FrameworkElement ?? image;
                var visible = image.IsVisible && window?.WindowState != WindowState.Minimized &&
                    scroller != null && scroller.IsAncestorOf(frame) &&
                    Rect.Intersect(new Rect(scroller.RenderSize), frame.TransformToAncestor(scroller)
                        .TransformBounds(new Rect(frame.RenderSize))) is { Width: > 0, Height: > 0 };
                if (!visible)
                {
                    CancelReader();
                    return;
                }
                if (reader == null && image.Source == null) _ = ReadAsync();
                return;
            }
            if (scroller != null && scroller.ActualHeight > 0)
            {
                if (!scroller.IsAncestorOf(image)) { StopWatching(); return; }
                var top = image.TranslatePoint(new Point(), scroller).Y;
                double overscan = Math.Clamp(scroller.ActualHeight * .5, 250, 600);
                firstOffset = scroller.VerticalOffset + top - scroller.ActualHeight - overscan - 1;
                lastOffset = scroller.VerticalOffset + top + image.ActualHeight + overscan + 1;
                if (top + image.ActualHeight < -overscan || top > scroller.ActualHeight + overscan) return;
            }
            StopWatching();
            if (reader == null && image.Source == null) _ = ReadAsync();
        }

        void Loaded(object sender, RoutedEventArgs args)
        {
            StopWatching();
            var parent = VisualTreeHelper.GetParent(image);
            // Horizontal shelves have their own scroll viewer. Only the page's vertical
            // viewport can tell whether this row should request artwork.
            while (parent != null && parent is not ScrollViewer { VerticalScrollBarVisibility: not ScrollBarVisibility.Disabled })
                parent = VisualTreeHelper.GetParent(parent);
            if (parent is ScrollViewer viewer)
            {
                scroller = viewer;
                scroller.ScrollChanged += Moved;
            }
            if (art.VisibleOnly)
            {
                window = Window.GetWindow(image);
                if (window != null) window.StateChanged += WindowChanged;
                image.IsVisibleChanged += VisibilityChanged;
            }
            Check();
        }
        image.Loaded += Loaded;
        image.Unloaded += Unloaded;
    }

    internal const string HoverShade = "#36000000";

    // A mouse click gives the outer card keyboard focus too. Only keyboard
    // navigation should keep a preview visible after the pointer moves away.
    private static bool KeyboardPreview(Button card) => card.IsKeyboardFocusWithin &&
        InputManager.Current.MostRecentInputDevice is KeyboardDevice;

    internal static bool PreviewActive(Button card) =>
        card.IsVisible && (card.IsMouseOver || KeyboardPreview(card));

    internal static void TrackPreview(Button card, Action<bool> highlight)
    {
        card.MouseEnter += (_, _) => highlight(card.IsVisible);
        card.MouseLeave += (_, _) => highlight(card.IsVisible && KeyboardPreview(card));
        card.IsKeyboardFocusWithinChanged += (_, _) => highlight(PreviewActive(card));
        // The library hides during playback and a cached page can be detached
        // before WPF routes MouseLeave. Neither path should retain the overlay.
        card.IsVisibleChanged += (_, _) => { if (!card.IsVisible) highlight(false); };
        card.Unloaded += (_, _) => highlight(false);
    }

    internal static Border WatchedMark()
    {
        var mark = Card(Icon(Glyph.Check, 12, "Accent"), GlassKind.Badge, Corners.Small);
        mark.Width = mark.Height = 24;
        mark.HorizontalAlignment = HorizontalAlignment.Right;
        return mark;
    }

    // An independent button owns the press until release. Its routed click must
    // not reach the surrounding details button, even for a touch or UIA invoke.
    internal static Button QuickPlay(string label, Action start)
    {
        var quick = Btn($"播放 {label}", start, "PosterPlay");
        quick.Content = Icon(Glyph.PlaySolid, 14);
        quick.Click += (_, e) => e.Handled = true;
        return quick;
    }

    internal static Grid ProgressBar(double fraction)
    {
        var track = new Grid { Height = 3, Background = ColorOf("#85000000"), VerticalAlignment = VerticalAlignment.Bottom };
        double ratio = Math.Clamp(fraction, .005, 1);
        track.ColumnDefinitions.Add(new() { Width = new(ratio, GridUnitType.Star) });
        track.ColumnDefinitions.Add(new() { Width = new(1 - ratio, GridUnitType.Star) });
        track.Children.Add(new Border { Background = ColorOf("Accent") });
        return track;
    }

    public static Button Create(Tile model, ArtCache images, CancellationToken ct, bool wide = false)
    {
        var frame = new Grid { Background = ColorOf("Surface") }.Rounded(Corners.Panel);
        frame.Children.Add(Column(Icon(model.Fallback, wide ? 24 : 28, "Muted"),
            new TextBlock
            {
                FontSize = 12,
                Foreground = ColorOf("Muted"),
                Text = model.Title,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                LineHeight = 20,
                MaxHeight = 40
            }.Space(12, 8, 12)));
        ((StackPanel)frame.Children[0]).VerticalAlignment = VerticalAlignment.Center;
        var image = Cover();
        if (model.Art?.VisibleOnly == true) image.Tag = frame.Children[0];
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        frame.Children.Add(image);

        var badges = new DockPanel { VerticalAlignment = VerticalAlignment.Top, Margin = new(8, 8, 8, 0) };
        if (model.Score.Length > 0)
        {
            var score = Card(Row(Icon(Glyph.Star, 10, "Star").Space(right: 4), Txt(model.Score, 12, "Star", true)),
                GlassKind.Badge, Corners.Small);
            score.HorizontalAlignment = HorizontalAlignment.Right;
            score.VerticalAlignment = VerticalAlignment.Top;
            score.Padding = new Thickness(6, 4, 6, 4);
            DockPanel.SetDock(score, Dock.Right);
            badges.Children.Add(score.Space(left: 4));
        }
        if (model.Badge.Length > 0)
        {
            string label = model.Score.Length > 0 ? model.Badge.Replace("Dolby Vision", "DV", StringComparison.Ordinal) : model.Badge;
            var chip = Pill(label);
            chip.VerticalAlignment = VerticalAlignment.Top;
            chip.Padding = new(6, 4, 6, 4);
            badges.Children.Add(chip);
        }
        if (badges.Children.Count != 0) frame.Children.Add(badges);
        if (model.Watched)
        {
            var done = WatchedMark();
            done.VerticalAlignment = VerticalAlignment.Bottom;
            frame.Children.Add(done.Space(right: 8, bottom: 8));
        }
        if (model.Progress > 0) frame.Children.Add(ProgressBar(model.Progress / 100));
        var hover = new Grid { Background = ColorOf(HoverShade), Visibility = Visibility.Hidden };
        var center = model.Play is { } start ? QuickPlay(model.Title, start) : null;
        if (center != null) hover.Children.Add(center);
        if (model.Logo != null)
        {
            var mark = new TitleArt(null, model.Logo, images, ct) { VerticalAlignment = VerticalAlignment.Bottom };
            mark.MaxHeight = wide ? 20 : 36;
            hover.Children.Add(mark.Space(12, 0, 12, wide ? 8 : 12));
        }
        frame.Children.Add(hover);
        var title = Txt(model.Title, 14, "Text", true);
        var info = Column(new RatioBox(model.Fallback == Glyph.Photo ? 4d / 3 : wide ? 16d / 9 : 2d / 3) { Child = frame },
            title.Space(top: 8), Txt(model.Subtitle, 13, "Muted").Space(top: 4, bottom: 4));
        var button = LinkTo(info, model.Title, model.Click);
        if (center != null) HorizontalShelf.RegisterCenterAction(button, center);
        string? action = model.Play != null ? null : model.Fallback == Glyph.Folder ? "打开媒体库" :
            model.Fallback == Glyph.Photo ? "查看图片" : "查看详情";
        AutomationProperties.SetHelpText(button, Format.Join(action, model.Subtitle, model.Badge));
        void Highlight(bool active)
        {
            if (active == (hover.Visibility == Visibility.Visible)) return;
            hover.Visibility = active ? Visibility.Visible : Visibility.Hidden;
            if (active) Fade(hover, 115);
            else hover.BeginAnimation(UIElement.OpacityProperty, null);
        }
        TrackPreview(button, Highlight);
        if (model.Art != null) WhenNearViewport(image, model.Art, images, ct);
        return button;
    }
}
