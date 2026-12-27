using System.Net;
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

internal static partial class Program
{
    private sealed class MovieLibrary() : DelegatingHandler(new LibraryHandler
    { WithRecommendations = true, MovieResume = TimeSpan.FromSeconds(625) })
    {
        public string? LastMovieHost { get; private set; }
        public int WatchAttempts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == "/emby/Users/fixture/Items/Movie-1") LastMovieHost = uri.Host;
            if (uri.AbsolutePath == "/emby/Users/fixture/PlayedItems/Movie-1" && ++WatchAttempts == 1)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            if (!uri.AbsolutePath.EndsWith("/Items/Resume", StringComparison.Ordinal)) return base.SendAsync(request, ct);
            string[] types = ["Movie", "Episode", "MusicVideo", "Recording"];
            var mixed = types.Select(type => new { Name = type, Type = type, Id = $"{type}-1" }).ToArray();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { Items = mixed, TotalRecordCount = mixed.Length })
            });
        }
    }

    private static async Task CheckMovieWatchAsync(MainWindow shell, MovieLibrary handler)
    {
        var header = shell.Page.Spotlight ?? throw new TestFailure("Missing movie header.");
        var mark = FindButtons(header, "观看状态").Single();
        var favorite = FindButtons(header, "收藏").Single();
        var edition = Descendants<ComboBox>(header).Single(c => AutomationProperties.GetName(c) == "播放版本");
        edition.SelectedIndex = 1;
        void Check(bool resume, bool played)
        {
            if (FindButtons(header, "继续 10:25").Any() != resume ||
                FindButtons(header, "从头播放").Any() != resume ||
                FindButtons(header, "立即播放").Any() == resume ||
                AutomationProperties.GetHelpText(mark) != (played ? "标记为未观看" : "标记为已观看") ||
                !header.IsAncestorOf(edition) || edition.SelectedIndex != 1)
                throw new TestFailure($"Movie action, restart, watch status or edition diverged after {handler.WatchAttempts} writes.");
        }
        Check(true, false);
        Fire(favorite);
        await Until(() => favorite.IsEnabled);
        Check(true, false);
        for (int i = 1; i <= 3; i++)
        {
            Fire(mark);
            await Until(() => handler.WatchAttempts == i && mark.IsEnabled, () => $"Movie watch request {i} did not finish.");
            // The first POST fails. A successful POST and DELETE must both
            // leave no resume control or retained ticks in the current header.
            Check(i == 1, i == 2);
        }
        Console.WriteLine("PASS  Movie watch/reset, refused write, favorite and retained edition.");
    }

    private static void CheckMovieCard(Button card)
    {
        HoverPoster(card, Mouse.MouseEnterEvent);
        card.UpdateLayout();
        var frame = Descendants<RatioBox>(card).Single();
        foreach (var x in new[] { 8, frame.ActualWidth / 2, frame.ActualWidth - 8 })
        {
            var target = frame.TranslatePoint(new Point(x, frame.ActualHeight / 2), card);
            var hit = card.InputHitTest(target) as DependencyObject;
            while (hit != null && hit is not Button) hit = VisualTreeHelper.GetParent(hit);
            if (hit != card) throw new TestFailure($"Movie hit target at {x:F1} DIP is not the details card.");
        }
        if (Descendants<Button>(card).Any() || Descendants<TextBlock>(card).Any(t => t.Text == Glyph.PlaySolid) ||
            !AutomationProperties.GetHelpText(card).Contains("查看详情"))
            throw new TestFailure("A movie poster still exposes a quick-play action.");
        HoverPoster(card, Mouse.MouseLeaveEvent);
    }

    private static async Task CheckMovieRoutingAsync()
    {
        var root = Directory.CreateTempSubdirectory("LovisPlayer-movie-");
        try
        {
            using var sheets = new OffscreenSheets();
            var handler = new MovieLibrary();
            using var services = new PlayerServices(root.FullName, new HttpClient(handler));
            var source = LibraryHandler.CreateSource();
            var other = new LibrarySource
            {
                Kind = SourceKind.Emby,
                Address = "https://another.invalid/emby/",
                Name = "第二媒体库",
                UserName = "测试二",
                UserId = "fixture",
                ServerId = "test",
                Secret = "fixture"
            };
            var settings = services.Settings;
            settings.Sources.AddRange([source, other]);
            settings.Player.Mute = true;
            settings.Record(new() { Title = "电影", SourceId = source.Key, ItemId = "Movie-1", EmbyType = "Movie" });
            settings.Record(new() { Title = "旧记录", SourceId = source.Key, ItemId = "Movie-4" });
            settings.Record(new() { Title = "单集", SourceId = source.Key, ItemId = "Episode-1", EmbyType = "Episode" });
            settings.Record(new() { Title = "外部电影", SourceId = other.Key, ItemId = "Movie-1", EmbyType = "Movie" });
            services.Select(source);
            var shell = new MainWindow(services) { Width = 1290, Height = 838 };
            OffscreenSheets.HideFromDesktop(shell);
            try
            {
                shell.Show();
                await Idle(shell);
                var resume = Descendants<HorizontalShelf>(shell.Page).First();
                var movie = FindButtons(resume, "Movie").Single();
                CheckMovieCard(movie);
                foreach (string name in new[] { "Episode", "MusicVideo", "Recording" })
                {
                    var card = FindButtons(resume, name).Single();
                    var play = Descendants<Button>(card).Single();
                    HoverPoster(card, Mouse.MouseEnterEvent);
                    if (!play.IsVisible) throw new TestFailure($"Missing quick play on {name}.");
                    if (name == "Episode")
                    {
                        shell.Hide();
                        shell.Show();
                        await Idle(shell);
                        if (play.IsVisible) throw new TestFailure("Quick play remained visible after the library returned.");
                    }
                    HoverPoster(card, Mouse.MouseLeaveEvent);
                }
                if (handler.LastMovieHost != null) throw new TestFailure("Browsing eagerly requested movie details.");
                await InvokeAsync(shell, movie);
                await CheckMovieWatchAsync(shell, handler);
                Require(shell, "立即播放");
                if (handler.LastMovieHost != new Uri(source.Address).Host) throw new TestFailure("Wrong movie detail source.");
                CheckMovieCard(FindButtons(shell.Page, "潮汐以外").Single());
                await InvokeAsync(shell, shell.BackButton);
                var libraries = Descendants<HorizontalShelf>(shell.Page).Last();
                foreach (string name in new[] { "电影", "剧集" })
                {
                    var library = FindButtons(libraries, name).Single();
                    HoverPoster(library, Mouse.MouseEnterEvent);
                    var hover = Descendants<Grid>(library).Single(grid => grid.Background?.ToString() == Poster.HoverShade);
                    if (!hover.IsVisible || Descendants<TextBlock>(hover).Any(t => t.Text == Glyph.Folder) ||
                        !AutomationProperties.GetHelpText(library).Contains("打开媒体库"))
                        throw new TestFailure("Library hover should shade the existing cover without a folder action.");
                    HoverPoster(library, Mouse.MouseLeaveEvent);
                }
                await InvokeAsync(shell, FindButtons(libraries, "电影").Single());
                var wall = FindButtons(shell.Page, "潮汐以外").Single();
                CheckMovieCard(wall);
                HoverPoster(wall, Mouse.MouseEnterEvent);
                await InvokeAsync(shell, wall);
                Require(shell, "立即播放");
                await InvokeAsync(shell, shell.BackButton);
                if (Descendants<Grid>(wall).Any(g => g.IsVisible && g.Background?.ToString() == Poster.HoverShade))
                    throw new TestFailure("Cached gallery retained the hover layer.");

                await ClickAsync(shell, "播放历史");
                Button History(string title) => FindButtons(shell.Page, title).Single();
                foreach (string title in new[] { "电影", "旧记录" })
                {
                    CheckMovieCard(History(title));
                    await InvokeAsync(shell, History(title));
                    Require(shell, "立即播放");
                    await InvokeAsync(shell, shell.BackButton);
                }
                if (!Descendants<Button>(History("单集")).Any()) throw new TestFailure("History lost episode play.");
                foreach (bool accept in new[] { false, true })
                {
                    var foreign = History("外部电影");
                    CheckMovieCard(foreign);
                    var answer = shell.Dispatcher.InvokeAsync(async () =>
                    {
                        try
                        {
                            var dialog = shell.OwnedWindows.OfType<Sheet>().Single();
                            if (!OffscreenSheets.Hidden(dialog) || !Text(dialog, other.Name))
                                throw new TestFailure("History did not identify the target library.");
                            Fire(FindButtons(dialog, accept ? "切换并查看" : "取消").Single());
                            await Until(() => !dialog.IsVisible, () => "Account switch dialog did not close.");
                        }
                        finally
                        {
                            foreach (var sheet in shell.OwnedWindows.OfType<Sheet>().ToArray()) sheet.Close();
                        }
                    }, DispatcherPriority.ApplicationIdle).Task.Unwrap();
                    Fire(foreign);
                    await answer;
                    await Idle(shell);
                    var expected = accept ? other : source;
                    if (services.Emby?.Server != expected || handler.LastMovieHost != new Uri(expected.Address).Host)
                        throw new TestFailure("Cross-account history resolved an ID on the wrong server.");
                }
                Require(shell, "立即播放");
                await InvokeAsync(shell, shell.BackButton);
                Require(shell, "外部电影");
                Console.WriteLine("PASS  Movie details on full posters, mixed resume, history, account confirmation and preview reset.");
            }
            finally { shell.Close(); }
        }
        finally { root.Delete(recursive: true); }
    }
}
