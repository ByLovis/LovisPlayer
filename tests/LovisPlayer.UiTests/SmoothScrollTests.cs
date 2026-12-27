using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LovisPlayer.Core;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

internal static class SmoothScrollTests
{
    internal static async Task RunAsync()
    {
        var nested = new SmoothScrollViewer { Height = 130, Content = new Border { Height = 1000 } };
        var shelf = new HorizontalShelf(200, _ => new Button { Height = 100 }, 180);
        var stack = new StackPanel { Children = { nested, shelf, new Border { Height = 12_000 } } };
        var page = new SmoothScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Template = (ControlTemplate)Application.Current.FindResource("PageViewport"),
            Content = stack
        };
        var window = new Window
        {
            Left = -21_000,
            Top = -21_000,
            Width = 920,
            Height = 540,
            WindowStartupLocation = WindowStartupLocation.Manual,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            ShowActivated = false,
            Content = page
        };
        try
        {
            window.Show();
            await Idle();
            Check(SmoothScrollViewer.WheelStep(0, 500) == 0 && SmoothScrollViewer.WheelStep(3, 500) == 72 &&
                SmoothScrollViewer.WheelStep(-1, 500) == 500, "Wheel settings were ignored.");
            Check(!Wheel(page, 120), "Top edge swallowed a wheel event.");
            double step = SmoothScrollViewer.WheelStep(SystemParameters.WheelScrollLines, page.ViewportHeight);
            if (step > 0)
            {
                await VerticalAsync(page, step);
                await NestedAsync(page, nested, shelf, step);
                await InterruptionsAsync(page);
            }
            else Check(!Wheel(page, -120), "Disabled mouse wheel scrolling was not respected.");
            await CheckActionsAsync(window);
            Console.WriteLine("PASS  Wheel preferences, smooth motion, precision packets, routing, interruption and page restoration.");
        }
        finally { window.Close(); }
    }

    private static async Task CheckActionsAsync(Window window)
    {
        var folder = Directory.CreateTempSubdirectory("LovisPlayer-rows-");
        try
        {
            using var cache = new ArtCache(folder.FullName);
            var stills = new FixtureStills();
            int opened = 0, played = 0;
            string[] names = ["星环观测站", "雪原回声", "遥远星河", "潮汐以外", "昼夜信号", "风暴之眼", "灯塔", "月落时分"];
            Button Card(int index, bool video)
            {
                int item = (index + (video ? 4 : 0)) % names.Length;
                var image = new Artwork($"test-{item}", 360, _ => Task.FromResult(stills.Episode(item + 1)));
                var tile = new Tile(names[item], video ? "第 1 集" : "2026 · 科幻", image, () => opened++,
                    video ? Glyph.Video : Glyph.Series, video ? "S01E01" : "4K HDR", Play: video ? () => played++ : null);
                return Poster.Create(tile, cache, CancellationToken.None, video);
            }

            var shows = new HorizontalShelf(8, i => Card(i, false), 150);
            var videos = new HorizontalShelf(8, i => Card(i, true), 200);
            window.Height = 616;
            window.Content = new StackPanel
            {
                Margin = new Thickness(24),
                Children =
                {
                    Ui.Txt("剧集", 20, "Text", true).Space(bottom: 12), shows,
                    Ui.Txt("继续观看", 20, "Text", true).Space(top: 20, bottom: 12), videos
                }
            };
            await Idle();
            await Until(() => Program.Descendants<Image>(window).All(image => image.Source != null), "Shelf stills missing.");
            var (show, next) = CheckHitZones(shows, false);
            var (video, _) = CheckHitZones(videos, true);
            await Program.CaptureAsync(window, "shelf-actions");
            show.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            video.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(opened == 1 && played == 1, "A centre action was lost or invoked twice.");
            await CheckPartialAsync(shows, false);
            await CheckPartialAsync(videos, true);
            CheckHitZones(shows, false);
            CheckHitZones(videos, true);
            next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(opened == 1 && played == 1 && shows.LeadingIndex > 1, "The paging button opened a poster.");
            var narrow = new HorizontalShelf(8, i => Card(i, false), 118) { Width = 656, VerticalAlignment = VerticalAlignment.Top };
            window.Content = narrow;
            await Idle();
            var (small, advance) = CheckHitZones(narrow, false);
            Check(small.ActualWidth is >= 117 and <= 120, "Smallest poster size was not exercised.");
            advance.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var row = (ScrollViewer)narrow.Children[0];
            await Until(() => row.HorizontalOffset > row.ScrollableWidth - .5, "Narrow shelf did not reach the end.");
            CheckHitZones(narrow, false, previous: true);
            Console.WriteLine("PASS  Unobstructed series artwork, translucent 32 DIP play surface, 44 DIP target and separate edge paging.");
        }
        finally { folder.Delete(recursive: true); }
    }

    private static void Hover(UIElement item) => item.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
    { RoutedEvent = Mouse.MouseEnterEvent });

    private static Button? Hit(HorizontalShelf row, Point p)
    {
        var hit = row.InputHitTest(p) as DependencyObject;
        while (hit != null && hit is not Button) hit = VisualTreeHelper.GetParent(hit);
        return hit as Button;
    }

    private static async Task CheckPartialAsync(HorizontalShelf row, bool video)
    {
        var viewport = (ScrollViewer)row.Children[0];
        const double spacing = 16;
        double width = Program.Descendants<Button>(row).First(b => AutomationProperties.GetPositionInSet(b) == 1).ActualWidth;
        foreach (bool left in new[] { true, false })
            foreach (double visible in new[] { 100d, 70d, 86d })
            {
                viewport.ScrollToHorizontalOffset(left ? width - visible : visible + spacing);
                await Idle();
                double x = left ? visible - width : row.ActualWidth - visible;
                var card = Program.Descendants<Button>(row).Single(b => AutomationProperties.GetPositionInSet(b) > 0 &&
                    Math.Abs(b.TranslatePoint(default, row).X - x) < 1.5);
                var arrow = Program.Descendants<Button>(row).Single(b => AutomationProperties.GetName(b) == (left ? "上一组" : "下一组"));
                Hover(row);
                Hover(card);
                row.UpdateLayout();
                var edge = arrow.TranslatePoint(new(arrow.ActualWidth / 2, arrow.ActualHeight / 2), row);
                Check(Hit(row, edge) == arrow, "A partial card hijacked a paging button.");
                if (!video)
                {
                    var detail = new Point(left ? visible - 8 : row.ActualWidth - visible + 8, edge.Y);
                    Check(!Program.Descendants<Button>(card).Any() && Hit(row, detail) == card &&
                        !Program.Descendants<TextBlock>(card).Any(t => t.Text == Glyph.Info),
                        "A partial series poster lost the detail target or added an extra action.");
                    continue;
                }
                var glyph = Program.Descendants<TextBlock>(card).Single(t => t.Text == Glyph.PlaySolid);
                var target = Program.Descendants<Button>(card).Single();
                if (visible < 84)
                {
                    Check(!glyph.IsVisible && !target.IsVisible,
                        "A clipped action was left visible beneath the paging arrow.");
                    continue;
                }
                var center = glyph.TranslatePoint(new(glyph.ActualWidth / 2, glyph.ActualHeight / 2), row);
                Check(glyph.IsVisible && Math.Abs(edge.X - center.X) > 39 &&
                    Hit(row, new(center.X - 20, center.Y)) == target && Hit(row, new(center.X + 20, center.Y)) == target,
                    "A partial card's 44 DIP action was not clear of the paging button.");
            }
        viewport.ScrollToHorizontalOffset(0);
        await Idle();
    }

    private static (Button Center, Button Next) CheckHitZones(HorizontalShelf row, bool video, bool previous = false)
    {
        var cards = Program.Descendants<Button>(row).Where(b => AutomationProperties.GetPositionInSet(b) > 0 &&
            b.TranslatePoint(default, row).X is var x && x >= -1 && x + b.ActualWidth <= row.ActualWidth + 1);
        var card = cards.MaxBy(b => (previous ? -1 : 1) * AutomationProperties.GetPositionInSet(b))!;
        var next = Program.Descendants<Button>(row).Single(b => AutomationProperties.GetName(b) == (previous ? "上一组" : "下一组"));
        Hover(row);
        Hover(card);
        row.UpdateLayout();
        var frame = Program.Descendants<RatioBox>(card).Single();
        var center = frame.TranslatePoint(new(frame.ActualWidth / 2, frame.ActualHeight / 2), row);
        var target = video ? Program.Descendants<Button>(card).Single() : card;
        var edge = next.TranslatePoint(new(0, next.ActualHeight / 2), row);
        double gap = previous ? center.X - edge.X - next.ActualWidth : edge.X - center.X;
        Check(next.IsVisible && !next.Focusable && next.ToolTip == null && card.ToolTip == null && Math.Abs(edge.Y - center.Y) <= 1 &&
            gap > 22 && Hit(row, new(edge.X + 12, edge.Y)) == next && Hit(row, center) == target,
            "The paging target overlapped an action on a complete card.");
        var symbols = Program.Descendants<TextBlock>(card).Where(t => t.IsVisible).Select(t => t.Text).ToList();
        Check(symbols.Contains(Glyph.PlaySolid) == video && !symbols.Contains(Glyph.Info) && !symbols.Contains(Glyph.Right) &&
            Program.Descendants<TextBlock>(next).Any(t => t.Text == (previous ? Glyph.Left : Glyph.Right)),
            "Unexpected hover icon or missing paging arrow.");
        if (video)
        {
            CheckPlaySurface(target);
            Check(Hit(row, new(center.X - 20, center.Y)) == target && Hit(row, new(center.X + 20, center.Y)) == target &&
                Hit(row, new(center.X - 25, center.Y)) == card, "The visible play surface changed the click boundary.");
        }
        else Check(!Program.Descendants<Button>(card).Any() && AutomationProperties.GetHelpText(card).Contains("查看详情"),
            "Series details must stay on the poster with an accessible label.");
        return (target, next);
    }

    internal static void CheckPlaySurface(Button play)
    {
        var plate = Program.Descendants<GlassBorder>(play).Single(g => g.Kind == GlassKind.QuickPlay);
        var glyph = Program.Descendants<TextBlock>(play).Single(t => t.Text == Glyph.PlaySolid);
        var center = plate.TranslatePoint(new Point(plate.ActualWidth / 2, plate.ActualHeight / 2), play);
        Check(play.ActualWidth is > 43 and < 45 && play.ActualHeight is > 43 and < 45 && !play.IsTabStop &&
            plate.ActualWidth is > 31 and < 33 && plate.ActualHeight is > 31 and < 33 && glyph.FontSize == 14 &&
            Math.Abs(center.X - play.ActualWidth / 2) < 1 && Math.Abs(center.Y - play.ActualHeight / 2) < 1,
            "The compact play surface must remain centered inside the full target.");
        if (!SystemParameters.HighContrast && LiquidGlass.GetAppearance(plate) != GlassAppearance.Opaque)
            Check(plate.Background is GradientBrush tint && tint.GradientStops.All(s => s.Color.A is >= 90 and <= 170),
                "The play surface no longer lets the poster show through.");
    }

    private static async Task VerticalAsync(SmoothScrollViewer page, double step)
    {
        List<double> offsets = [];
        void Record(object sender, ScrollChangedEventArgs e)
        {
            if (e.OriginalSource == page && e.VerticalChange != 0) offsets.Add(page.VerticalOffset);
        }
        page.ScrollChanged += Record;
        for (int i = 0; i < 4; i++) Check(Wheel(page, -120), "Lost a wheel tick.");
        Check(page.IsAnimating == SystemParameters.ClientAreaAnimation, "Animation preference was ignored.");
        await Until(() => !page.IsAnimating, "The vertical frame clock did not stop.");
        page.ScrollChanged -= Record;
        Check(Math.Abs(page.VerticalOffset - step * 4) < .8, "Burst lost displacement.");
        Check(offsets.SequenceEqual(offsets.Order()) && (!SystemParameters.ClientAreaAnimation || offsets.Count > 1),
            "Wheel motion jumped or ran backwards.");
        Console.WriteLine($"  Wheel · {offsets.Count} positions, {page.VerticalOffset:F1} DIP for four notches.");

        for (int i = 0; i < 5; i++) Wheel(page, -120);
        await Until(() => page.VerticalOffset > step * 4 + 1, "The second burst did not start.");
        double beforeReverse = page.VerticalOffset;
        Wheel(page, 120);
        await Until(() => !page.IsAnimating, "Reverse scroll did not settle.");
        Check(page.VerticalOffset < beforeReverse, "A reverse tick kept moving in the old direction.");

        page.ScrollToTop();
        await Idle();
        for (int i = 0; i < 120; i++) Wheel(page, -1);
        Check(!page.IsAnimating, "Precision scrolling acquired artificial inertia.");
        await Idle();
        Check(Math.Abs(page.VerticalOffset - step) < .8, "Subpixel precision packets were lost before layout.");
        page.ScrollToTop();
        await Idle();
    }

    private static async Task NestedAsync(SmoothScrollViewer page, SmoothScrollViewer nested, HorizontalShelf shelf, double step)
    {
        Check(Wheel(nested, -30), "Nested view did not receive wheel input.");
        await Idle();
        Check(nested.VerticalOffset > 0 && page.VerticalOffset == 0, "The outer view stole an inner wheel event.");
        nested.ScrollToEnd();
        await Idle();
        Check(Wheel(nested, -30), "The nested edge blocked its parent.");
        await Idle();
        Check(Math.Abs(page.VerticalOffset - step / 4) < .8, "A boundary event was lost or counted twice.");

        var row = (ScrollViewer)shelf.Children[0];
        double before = page.VerticalOffset;
        Check(Wheel(shelf, -120), "The row did not accept a full tick.");
        await Until(() => row.HorizontalOffset > 10, "The row did not move.");
        Check(page.VerticalOffset == before, "An interior row tick moved both axes.");
        Wheel(shelf, 120);
        await Until(() => row.HorizontalOffset < 1, "The row did not reverse.");
        Check(Wheel(shelf, 120), "A row at the edge trapped scrolling.");
        await Until(() => !page.IsAnimating && page.VerticalOffset < 1, "The parent did not receive edge scrolling.");

        Wheel(page, -240);
        Check(Wheel(nested, 30) && !page.IsAnimating, "The parent coasted beneath a nested gesture.");
        await Idle();
        Wheel(page, -240);
        Check(Wheel(shelf, -30) && !page.IsAnimating, "The parent coasted beneath a shelf gesture.");
        await Idle();
        page.ScrollToTop();
        await Idle();
    }

    private static async Task InterruptionsAsync(SmoothScrollViewer page)
    {
        // End the precision gesture, then interrupt discrete motion via non-wheel input.
        await Task.Delay(130);
        Wheel(page, -360);
        await Until(() => page.VerticalOffset > 1, "No motion before direct positioning.");
        page.ScrollToVerticalOffset(177);
        await Until(() => !page.IsAnimating, "Direct positioning left a stale target.");
        Check(Math.Abs(page.VerticalOffset - 177) < 1, "Motion overrode a direct position.");
        Wheel(page, -360);
        page.Content = new Border { Height = 9000 };
        page.ScrollToVerticalOffset(88);
        await Idle();
        Check(!page.IsAnimating && Math.Abs(page.VerticalOffset - 88) < 1, "A replaced page inherited the prior motion.");
        Wheel(page, -1);
        page.Content = new Border { Height = 9100 };
        page.ScrollToVerticalOffset(88);
        await Idle();
        Check(!page.IsAnimating && Math.Abs(page.VerticalOffset - 88) < .5, "A pending touchpad packet crossed a page change.");
        await Task.Delay(130);
        Wheel(page, -240);
        await Until(() => page.VerticalOffset > 89, "No motion before content contraction.");
        ((Border)page.Content).Height = 120;
        await Until(() => !page.IsAnimating && page.VerticalOffset == 0, "A contracted document left unreachable motion.");
        ((Border)page.Content).Height = 9000;
        await Idle();
        Wheel(page, -120);
        page.Visibility = Visibility.Collapsed;
        await Idle();
        Check(!page.IsAnimating, "A hidden viewer retained the frame clock.");
    }

    private static bool Wheel(UIElement target, int delta)
    {
        var args = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta)
        { RoutedEvent = Mouse.PreviewMouseWheelEvent };
        target.RaiseEvent(args);
        if (!args.Handled)
        {
            args.RoutedEvent = Mouse.MouseWheelEvent;
            target.RaiseEvent(args);
        }
        return args.Handled;
    }

    private static async Task Idle() => await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

    private static async Task Until(Func<bool> done, string message)
    {
        long deadline = Environment.TickCount64 + 3000;
        do
        {
            await Task.Delay(10);
            await Idle();
            if (done()) return;
        }
        while (Environment.TickCount64 < deadline);
        throw new InvalidOperationException(message);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
