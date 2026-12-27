using System.Net.Http.Json;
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

namespace LovisPlayer.UiTests;

internal static partial class EpisodeShelfTests
{
    internal static async Task RunAsync(MainWindow shell, LibraryHandler handler)
    {
        CheckFileFacts();
        await CheckSeasonRequestsAsync();
        CheckCardTargets(shell);
        var shelf = Descendants<HorizontalShelf>(shell.Page).Single(s => AutomationProperties.GetName(s) == "本季剧集");
        var view = Descendants<ScrollViewer>(shelf).First();
        var cards = CompactCards(shelf);
        if (cards.Length is < 2 or >= 8 || cards.Any(b => AutomationProperties.GetSizeOfSet(b) != 8) ||
            cards.Select(b => b.TranslatePoint(default, shelf).Y).Distinct().Count() != 1)
            throw new InvalidOperationException("A season must use one virtualized row.");
        CheckTiming(cards[0], 88);
        if (!Wheel(shelf, -120)) throw new InvalidOperationException("Episode wheel did not scroll.");
        await UntilAsync(() => view.HorizontalOffset >= cards[0].ActualWidth, "Wheel offset");
        var arrow = Descendants<Button>(shelf).Single(b => AutomationProperties.GetName(b) == "下一组");
        arrow.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (4 * cards[0].ActualWidth + 48 > shelf.ActualWidth + 2)
            arrow.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => view.HorizontalOffset >= view.ScrollableWidth - 1, "Next page");
        if (Wheel(shelf, -120)) throw new InvalidOperationException("End of season trapped vertical scrolling.");
        var locate = Descendants<Button>(shell.Page).First(b => AutomationProperties.GetName(b).StartsWith("定位第"));
        locate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => view.HorizontalOffset < 1, "Return to current episode");
        await LongSeasonAsync(shell);
        await EpisodeVersionsAsync(shell);
        await WatchMarksAsync(shell, handler);
        await SeasonWatchAsync(shell, handler);
        await SwitchSeasonAsync(shell);
        Console.WriteLine("PASS  Compact episode cards, header versions, season requests, navigation, scrolling, keyboard and 1,000-item virtualization.");
    }

    private static void CheckCardTargets(MainWindow shell)
    {
        var owner = shell.Page;
        using var http = new HttpClient(new SeasonHandler());
        var client = new EmbyClient(http, LibraryHandler.CreateSource(), "test");
        var episode = new MediaItem { Id = "test-episode", Type = "Episode", Name = "测试集", IndexNumber = 1 };
        MediaItem[] queue = [episode];
        int plays = 0;
        var playback = new DetailPlayback(episode, (target, _, version, list) =>
        {
            if (target != episode || list != queue || version != "selected")
                throw new InvalidOperationException("The play hotspot lost its episode, edition or queue.");
            plays++;
        });
        playback.Select(new MediaSource { Id = "selected" });
        var card = shell.EpisodeCard(client, queue, 0, playback, CancellationToken.None);
        card.Width = 240;
        owner.Children.Add(card);
        try
        {
            shell.UpdateLayout();
            var frame = Descendants<RatioBox>(card).Single();
            var play = Descendants<Button>(card).Single();
            Button? Hit(double x, double y)
            {
                var hit = card.InputHitTest(frame.TranslatePoint(new(x, y), card)) as DependencyObject;
                while (hit != null && hit is not Button) hit = VisualTreeHelper.GetParent(hit);
                return hit as Button;
            }
            double centerX = frame.ActualWidth / 2, centerY = frame.ActualHeight / 2;
            void CheckTargets()
            {
                if (play.ActualWidth is < 43 or > 45 || play.ActualHeight is < 43 or > 45 || play.IsTabStop ||
                    Hit(centerX, centerY) != play || Hit(centerX + 18, centerY) != play ||
                    Hit(centerX + 26, centerY) != card || Hit(8, centerY) != card ||
                    Hit(frame.ActualWidth - 8, centerY) != card || Hit(centerX, frame.ActualHeight + 14) != card)
                    throw new InvalidOperationException("Episode play and detail targets overlap or shifted.");
            }
            CheckTargets();
            card.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.MouseEnterEvent });
            SmoothScrollTests.CheckPlaySurface(play);
            CheckTargets();
            play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (plays != 1 || shell.Page != owner)
                throw new InvalidOperationException("One click on the play hotspot must play once without navigating.");
            if (Keyboard.Modifiers == ModifierKeys.None)
            {
                card.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(card),
                    Environment.TickCount, Key.Enter)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                if (plays != 2 || shell.Page != owner) throw new InvalidOperationException("Enter no longer plays the episode.");
            }
        }
        finally { owner.Children.Remove(card); }
    }

    private static async Task WatchMarksAsync(MainWindow shell, LibraryHandler handler)
    {
        var series = shell.Page;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = handler.BeforeReply;
        int attempts = 0;
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        static Button First(MainWindow.PageContent page) => Cards(page.Episodes!.Value.Shelf)
            .Single(card => AutomationProperties.GetPositionInSet(card) == 1);
        static bool Marked(Button card) => AutomationProperties.GetItemStatus(card) == "已观看" &&
            Descendants<Border>(card).Any(b => AutomationProperties.GetName(b) == "已观看" &&
                b.VerticalAlignment == VerticalAlignment.Top && b.HorizontalAlignment == HorizontalAlignment.Right);
        handler.BeforeReply = async (path, ct) =>
        {
            if (old != null) await old(path, ct);
            if (!path.EndsWith("/PlayedItems/Episode-1", StringComparison.Ordinal)) return;
            if (Interlocked.Increment(ref attempts) == 2) throw new HttpRequestException("Rejected by fixture.");
            await gate.Task.WaitAsync(ct);
        };
        try
        {
            var original = First(series);
            Click(original);
            await UntilAsync(() => shell.Page != series && shell.Page.IsLoaded && shell.Busy.Visibility == Visibility.Collapsed &&
                shell.Page.Episodes != null, "Click outside the play button to open details");
            var detail = shell.Page;
            var card = First(detail);
            var toggle = Descendants<Button>(detail).Single(b => AutomationProperties.GetName(b) == "观看状态");
            var neighbor = Cards(detail.Episodes!.Value.Shelf).Single(b => AutomationProperties.GetPositionInSet(b) == 2);
            var duration = Descendants<TextBlock>(neighbor).Single(b => b.Text == "1:28:00");
            Click(toggle);
            if (!Marked(card) || toggle.IsEnabled || !ReferenceEquals(First(detail), card))
                throw new InvalidOperationException("The watched badge did not update immediately on the current episode.");
            if (Marked(neighbor) || !neighbor.IsAncestorOf(duration))
                throw new InvalidOperationException("A watch edit rebuilt an unrelated episode.");
            await UntilAsync(() => Volatile.Read(ref attempts) == 1, "Played request queued");
            Click(shell.BackButton);
            await UntilAsync(() => shell.Page == series && original.IsLoaded && Marked(original), "Pending mark on cached series");
            gate.SetResult();
            await UntilAsync(() => toggle.IsEnabled, "Played request completed");
            Click(shell.NextButton);
            await UntilAsync(() => shell.Page == detail && card.IsLoaded && Marked(card), "Saved mark on cached details");
            Click(toggle);
            if (Marked(card)) throw new InvalidOperationException("Undo did not remove the watched badge immediately.");
            await UntilAsync(() => toggle.IsEnabled && Marked(card), "Failed undo must restore the watched badge");
            Click(toggle);
            await UntilAsync(() => toggle.IsEnabled && !Marked(card), "Undo the watched flag");
            Click(shell.BackButton);
            await UntilAsync(() => shell.Page == series && original.IsLoaded && !Marked(original), "Undo on cached series");
            if (attempts != 3 || !ReferenceEquals(original, First(series)))
                throw new InvalidOperationException("A watch edit reloaded the row or duplicated a request.");

            // Submit a mark from the header, then leave before the season response
            // has arrived. The page can be discarded but the user's edit must finish.
            gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var blockRow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var markHandler = handler.BeforeReply;
            handler.BeforeReply = (path, ct) => path.EndsWith("/Episodes", StringComparison.Ordinal)
                ? blockRow.Task.WaitAsync(ct) : markHandler(path, ct);
            Click(original);
            Button? WatchButton() => Descendants<Button>(shell.Page).SingleOrDefault(b => AutomationProperties.GetName(b) == "观看状态");
            await UntilAsync(() => shell.Page != series && WatchButton() != null, "Episode header before season");
            var early = WatchButton()!;
            Click(early);
            await UntilAsync(() => Volatile.Read(ref attempts) == 4, "Early watch request started");
            Click(shell.BackButton);
            await UntilAsync(() => shell.Page == series && original.IsLoaded && Marked(original), "Leave an incomplete episode");
            gate.SetResult();
            blockRow.SetResult();
            await UntilAsync(() => early.IsEnabled, "Early edit finished");
            if (!Marked(original)) throw new InvalidOperationException("Leaving a loading page aborted the watch edit.");
            Click(original);
            await UntilAsync(() => shell.Page != series && shell.Page.IsLoaded && shell.Busy.Visibility == Visibility.Collapsed &&
                shell.Page.Episodes != null && Marked(First(shell.Page)), "Watch flag persisted on the server");
            Click(WatchButton()!);
            await UntilAsync(() => WatchButton()?.IsEnabled == true && !Marked(First(shell.Page)), "Reset fixture watch state");
            Click(shell.BackButton);
            await UntilAsync(() => shell.Page == series && original.IsLoaded && !Marked(original), "Restore original episode state");
            Console.WriteLine("PASS  Episode hit targets, immediate watch badges, cached pages, rejection rollback and undo.");
        }
        finally
        {
            gate.TrySetResult();
            handler.BeforeReply = old;
        }
    }

    internal static Button[] CompactCards(HorizontalShelf shelf)
    {
        var cards = Cards(shelf);
        foreach (var card in cards)
        {
            if (card.Content is not StackPanel body || body.Children.Count != 2 ||
                body.Children[0] is not RatioBox || body.Children[1] is not TextBlock title ||
                title.TextWrapping != TextWrapping.NoWrap || string.IsNullOrWhiteSpace(title.Text))
                throw new InvalidOperationException("An episode needs a thumbnail and a single title line.");
            if (card.ToolTip != null || Descendants<FrameworkElement>(card).Any(e => e.ToolTip != null))
                throw new InvalidOperationException("An episode card still displays a hover popup.");
            if (AutomationProperties.GetName(card) != title.Text || !AutomationProperties.GetHelpText(card).Contains("Shift + F10"))
                throw new InvalidOperationException("The episode name or keyboard help was lost.");
        }
        return cards;
    }

    private static void CheckTiming(Button card, int minutes)
    {
        double seconds = TimeSpan.FromMinutes(minutes).TotalSeconds;
        string text = string.Join(' ', Descendants<TextBlock>(card).Select(t => t.Text));
        string help = AutomationProperties.GetHelpText(card);
        if (!text.Contains(Format.Time(seconds)) || !help.Contains(Format.Duration(seconds)))
            throw new InvalidOperationException("Episode duration missing or out of sync.");
        string content = $"{text} {help}";
        foreach (string field in new[] { "4K", "HEVC", "HDR", "10 bit", "E-AC-3", "MKV", "GB", "H.264", "MP4", "AAC" })
            if (content.Contains(field)) throw new InvalidOperationException("Episode card still contains " + field);
    }

    private static async Task EpisodeVersionsAsync(MainWindow shell)
    {
        var series = shell.Page;
        HorizontalShelf Row() => Descendants<HorizontalShelf>(shell.Page).Single(s => AutomationProperties.GetName(s) == "本季剧集");
        static string Text(DependencyObject parent) => string.Join(' ', Descendants<TextBlock>(parent).Select(t => t.Text));
        var opener = Cards(Row()).Single(b => AutomationProperties.GetPositionInSet(b) == 1);
        // Inspect the UI between the detail and season continuations. A polling interval
        // can easily miss the first button when using the fast in-memory fixture.
        Button? PlayButton() => shell.Page.Spotlight is { } stage
            ? Descendants<Button>(stage).FirstOrDefault(b => AutomationProperties.GetName(b) == "立即播放") : null;
        Button? earlyPlay = null;
        void ObserveHeader(object? sender, DispatcherHookEventArgs e)
        {
            if (shell.Dispatcher.CheckAccess() && shell.Page != series && shell.Page.Episodes == null)
                earlyPlay ??= PlayButton();
        }
        shell.Dispatcher.Hooks.OperationCompleted += ObserveHeader;
        try
        {
            opener.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(opener),
                Environment.TickCount, Key.Apps)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            await UntilAsync(() => shell.Page != series && shell.Busy.Visibility == Visibility.Collapsed &&
                Descendants<ComboBox>(shell.Page).Any(c => AutomationProperties.GetName(c) == "播放版本"), "Episode detail");
        }
        finally { shell.Dispatcher.Hooks.OperationCompleted -= ObserveHeader; }
        if (earlyPlay == null || !ReferenceEquals(earlyPlay, PlayButton()))
            throw new InvalidOperationException("Loading the season replaced the episode play button.");
        var versions = Descendants<ComboBox>(shell.Page).Single(c => AutomationProperties.GetName(c) == "播放版本");
        var row = Row();
        Button? CurrentCard() => Cards(row).FirstOrDefault(b => AutomationProperties.GetPositionInSet(b) == 1);
        await UntilAsync(() => CurrentCard()?.IsLoaded == true, "Episode card loaded");
        var original = CurrentCard()!;
        versions.SelectedIndex = 1;
        void CheckAlternate(Button card)
        {
            string facts = Text(shell.Page.Spotlight!);
            foreach (string label in new[] { "1080P", "H.264", "SDR", "8 bit", "AAC", "MP4", "1 GB" })
                if (!facts.Contains(label)) throw new InvalidOperationException("Alternate episode header missing " + label);
            if (facts.Contains("MKV")) throw new InvalidOperationException("Episode header mixed two versions.");
            CheckTiming(card, 72);
            CheckTiming(CompactCards(row).Single(b => AutomationProperties.GetPositionInSet(b) == 2), 88);
        }
        CheckAlternate(original);
        row.Center(7);
        await UntilAsync(() => CurrentCard() == null && !original.IsLoaded, "Virtualize selected episode");
        row.Center(0);
        await UntilAsync(() => CurrentCard()?.IsLoaded == true, "Remount selected episode");
        var restored = CurrentCard()!;
        CheckAlternate(restored);
        var previous = shell.Page;
        await shell.RefreshAfterPlaybackAsync();
        if (shell.Page == previous || shell.Scroller.Content != shell.Page)
            throw new InvalidOperationException("The updated episode did not replace the visible page.");
        versions = Descendants<ComboBox>(shell.Page).Single(c => AutomationProperties.GetName(c) == "播放版本");
        if (versions.SelectedIndex != 1) throw new InvalidOperationException("A progress update reset the version.");
        row = Row();
        await UntilAsync(() => CurrentCard()?.IsLoaded == true, "Episode restored after playback");
        restored = CurrentCard()!;
        CheckAlternate(restored);
        versions.SelectedIndex = 0;
        CheckTiming(restored, 88);
        string originalFacts = Text(shell.Page.Spotlight!);
        if (!originalFacts.Contains("E-AC-3 5.1") || !originalFacts.Contains("4 GB") || originalFacts.Contains("MP4"))
            throw new InvalidOperationException("Episode header failed to restore its original version.");
        shell.BackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => shell.Page == series && series.IsLoaded, "Return to series after choosing versions");

        var second = CompactCards(Row()).Single(b => AutomationProperties.GetPositionInSet(b) == 2);
        var rightClick = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Right)
        { RoutedEvent = UIElement.MouseRightButtonUpEvent };
        second.RaiseEvent(rightClick);
        if (!rightClick.Handled) throw new InvalidOperationException("Right-click on the episode did not open details.");
        await UntilAsync(() => shell.Page != series && shell.Busy.Visibility == Visibility.Collapsed &&
            shell.Page.Spotlight is { } stage && Text(stage).Contains("S01E02"), "Right-click episode details");
        shell.BackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => shell.Page == series && series.IsLoaded, "Return from episode details");
    }

    private static async Task SwitchSeasonAsync(MainWindow shell)
    {
        var owner = shell.Page;
        var picker = Descendants<ComboBox>(owner).Single(c => AutomationProperties.GetName(c) == "选择季");
        bool CanPlay(string number) => Descendants<Button>(shell.Page).Any(b =>
            b.IsEnabled && AutomationProperties.GetName(b) == "播放 " + number);
        picker.SelectedIndex = 1;
        picker.SelectedIndex = 0;
        await UntilAsync(() => CanPlay("S01E01"), "Superseded season change");
        // A delayed refresh on return from playback must yield to an action on the
        // still-visible page, including one initiated directly by an accessibility client.
        var delayed = shell.RefreshAfterPlaybackAsync();
        if (shell.Scroller.Content != owner || shell.Page == owner)
            throw new InvalidOperationException("The progress refresh did not stage its content.");
        picker.SelectedIndex = 1;
        await delayed.WaitAsync(TimeSpan.FromSeconds(4));
        await UntilAsync(() => CanPlay("S02E01") && picker.SelectedIndex == 1, "Season change");
        if (owner != shell.Page || !owner.IsAncestorOf(picker)) throw new InvalidOperationException("Season replaced the detail page.");

        var shelf = Descendants<HorizontalShelf>(owner).Single(s => AutomationProperties.GetName(s) == "本季剧集");
        await UntilAsync(() => shelf.IsLoaded && shelf.ActualWidth > 0, "Second season mounted");
        var view = Descendants<ScrollViewer>(shelf).First();
        // Native horizontal input does not raise PreviewMouseWheel on the main window.
        var swipeRefresh = shell.RefreshAfterPlaybackAsync();
        if (shell.Scroller.Content != owner || shelf.WheelBy(-30) || shell.Page == owner)
            throw new InvalidOperationException("A gesture at the shelf boundary interrupted the refresh.");
        for (int i = 0; i < 4; i++) shelf.WheelBy(30);
        await swipeRefresh.WaitAsync(TimeSpan.FromSeconds(4));
        if (shell.Page != owner || shell.Scroller.Content != owner)
            throw new InvalidOperationException("The refresh replaced a shelf while it was being scrolled.");
        await UntilAsync(() => view.HorizontalOffset >= Cards(shelf)[0].ActualWidth, "High-resolution horizontal wheel");
        double offset = view.HorizontalOffset;
        if (Cards(shelf).Count(b => b.IsTabStop) != 1)
            throw new InvalidOperationException("A season should have a single Tab stop.");

        // Navigate during an outstanding request. The cached page must retain its last committed season.
        picker.SelectedIndex = 0;
        Descendants<Button>(shell).First(b => AutomationProperties.GetName(b) == "首页")
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => shell.Page != owner && shell.Busy.Visibility == Visibility.Collapsed, "Leave season");
        shell.BackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => owner == shell.Page && picker.SelectedIndex == 1 && CanPlay("S02E01") &&
            shelf.IsLoaded && Math.Abs(view.HorizontalOffset - offset) < 2, "Restore cached season and horizontal position");

        // Simulate a completed session on the following history entry. Back should
        // immediately reuse this row, then replace it quietly with updated progress.
        shell.NextButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => shell.Page != owner && shell.Busy.Visibility == Visibility.Collapsed, "Other history entry");
        shell.MarkProgressOutdated();
        shell.BackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (shell.Scroller.Content != owner || shell.Page != owner || shell.Busy.IsVisible)
            throw new InvalidOperationException("Playback unnecessarily cleared a recent page.");
        await UntilAsync(() => shell.Page != owner && shell.Scroller.Content == shell.Page &&
            shell.Busy.Visibility == Visibility.Collapsed && shell.Page.IsLoaded, "Refresh cached progress");
        var refreshed = Descendants<HorizontalShelf>(shell.Page).Single(s => AutomationProperties.GetName(s) == "本季剧集");
        var horizontal = Descendants<ScrollViewer>(refreshed).First();
        await UntilAsync(() => CanPlay("S02E01") && Math.Abs(horizontal.HorizontalOffset - offset) < 2,
            "Refreshing cached progress lost the season or horizontal position");
        Console.WriteLine("PASS  Instant post-playback restore, quiet progress update and preserved version, season and scroll.");
    }

    private static async Task LongSeasonAsync(MainWindow shell)
    {
        int created = 0;
        var shelf = new HorizontalShelf(1000, _ => { created++; return new Button { Height = 120 }; }, 226, 625, wheel: false);
        shell.Page.Children.Add(shelf);
        try
        {
            bool Visible(int index) => Cards(shelf).Any(b => AutomationProperties.GetPositionInSet(b) == index + 1 &&
                b.TranslatePoint(default, shelf).X is var x && x >= -1 && x + b.ActualWidth <= shelf.ActualWidth + 1);
            await UntilAsync(() => Visible(625), "Initial resume position");
            if (Keyboard.Modifiers == ModifierKeys.None && Wheel(shelf, -120))
                throw new InvalidOperationException("Home shelves intercepted ordinary page scrolling.");
            shelf.Center(875);
            await UntilAsync(() => Visible(875), "Long jump");
            shelf.Width = 728;
            await UntilAsync(() => Math.Abs(shelf.ActualWidth - 728) < 1 && Visible(875), "Resize");
            foreach (var (key, index) in new[] { (Key.End, 999), (Key.Home, 0) })
            {
                shelf.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(shelf),
                    Environment.TickCount, key)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                await UntilAsync(() => Visible(index), "Episode keyboard " + key);
            }
            if (created > 48 || Cards(shelf).Length > 7)
                throw new InvalidOperationException($"Long jump realized {created} cards.");
        }
        finally { shell.Page.Children.Remove(shelf); }
    }

    private static void CheckFileFacts()
    {
        var original = new MediaSource { Id = "original", MediaStreams = [] };
        var alternate = new MediaSource
        {
            Id = "alternate",
            MediaStreams =
            [
                new() { Type = "Video", Width = 1920, Codec = "h264", VideoRange = "SDR" },
                new() { Type = "Audio", Codec = "dts", Profile = "DTS-HD MA", Channels = 8 }
            ]
        };
        var item = new MediaItem
        {
            Id = "episode",
            Container = "mkv",
            Size = 1L << 30,
            MediaSources = [original, alternate],
            MediaStreams = [new() { Type = "Video", Width = 3840, ExtendedVideoType = "Hdr10Plus" }]
        };
        var first = MediaFileFacts.From(item);
        var second = MediaFileFacts.From(item, alternate);
        if (first is not { Resolution: "4K", Range: "HDR10+", Size: "1 GB" } ||
            second is not { Resolution: "1080P", Codec: "H.264", Range: "SDR", Audio: "DTS-HD MA 8 声道", Size: "", Container: "" } ||
            MediaFileFacts.From(new()) is not { Resolution: "", Range: "", Codec: "", Depth: "", Audio: "", Container: "", Size: "" })
            throw new InvalidOperationException("Missing values or alternate versions mixed unrelated file metadata.");

        var copy = new MediaItem { Id = item.Id };
        var neighbor = new MediaItem { Id = "next" };
        MediaItem[] queue = [copy, neighbor];
        var calls = new List<(string Item, string? Version, bool Restart)>();
        var playback = new DetailPlayback(item, (target, restart, version, siblings) =>
        {
            if (!ReferenceEquals(queue, siblings)) throw new InvalidOperationException("Episode queue was replaced.");
            calls.Add((target.Id, version, restart));
        });
        playback.Select(original);
        if (playback.SourceFor(copy) != original) throw new InvalidOperationException("The current episode lost its version.");
        playback.Select(alternate);
        playback.Start(item, queue);
        playback.Start(copy, queue);
        playback.Start(copy, queue, true);
        playback.Start(neighbor, queue);
        if (calls is not [("episode", "alternate", false), ("episode", "alternate", false),
            ("episode", "alternate", true), ("next", null, false)])
            throw new InvalidOperationException("Episode play, restart and header must agree without changing other episodes.");
    }

    private static async Task CheckSeasonRequestsAsync()
    {
        var handler = new SeasonHandler();
        using var http = new HttpClient(handler);
        var client = new EmbyClient(http, LibraryHandler.CreateSource(), "test");
        await client.SeasonsAsync("series");
        await client.NextUpAsync("series");
        await client.EpisodesAsync("series", "s2");
        if (handler.Requests != 3) throw new InvalidOperationException("Unexpected season request count.");
    }

    private sealed class SeasonHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            string query = Uri.UnescapeDataString(uri.Query);
            bool valid = uri.AbsolutePath switch
            {
                "/emby/Shows/series/Seasons" => true,
                "/emby/Shows/NextUp" => query.Contains("SeriesId=series"),
                "/emby/Shows/series/Episodes" => query.Contains("SeasonId=s2") && query.Contains("IsMissing=false"),
                _ => false
            };
            if (!valid || !query.Contains("UserId=fixture") || query.Contains("MediaStreams") ||
                query.Contains("MediaSources") || query.Contains("Size"))
                throw new InvalidOperationException("Season browsing should only request summaries and progress.");
            Requests++;
            return Task.FromResult(new HttpResponseMessage { Content = JsonContent.Create(new ItemPage()) });
        }
    }

    private static bool Wheel(HorizontalShelf shelf, int delta)
    {
        var e = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = Mouse.PreviewMouseWheelEvent };
        shelf.RaiseEvent(e);
        return e.Handled;
    }

    private static Button[] Cards(HorizontalShelf shelf) => Descendants<Button>(shelf)
        .Where(b => AutomationProperties.GetPositionInSet(b) > 0).OrderBy(AutomationProperties.GetPositionInSet).ToArray();

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static async Task UntilAsync(Func<bool> condition, string operation)
    {
        var start = Environment.TickCount64;
        while (!condition())
        {
            if (Environment.TickCount64 - start > 5_000) throw new TimeoutException(operation);
            await Task.Delay(20);
        }
    }
}
