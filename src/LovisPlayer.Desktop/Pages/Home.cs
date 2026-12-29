using System.Windows.Media.Imaging;

namespace LovisPlayer.Desktop;

public partial class MainWindow
{
    private async Task HomeAsync(CancellationToken ct)
    {
        if (Emby is not { } client)
        {
            Welcome();
            var recent = Options.History.Where(h => h.SourceId == null ||
                Options.Sources.Any(s => s.Key == h.SourceId && s.Kind != SourceKind.Emby)).Take(12).ToList();
            if (recent.Count > 0)
                Shelf("最近播放", recent.Select(ToHistoryTile).ToList(), true, () => Navigate(Route.History));
            QuickStart();
            DisplayTestCard();
            return;
        }

        await client.EnsureVerifiedAsync(ct);
        ct.ThrowIfCancellationRequested();
        // Even an episode not on screen can change Continue Watching or Next Up.
        ObserveWatchList(static _ => true);
        var moviesQuery = new LibraryQuery(Types: "Movie", Limit: 18, Filter: Options.HideWatched ? "IsUnplayed" : null);
        var showsQuery = moviesQuery with { Types = "Series" };
        var today = DateOnly.FromDateTime(DateTime.Today);
        bool hideWatched = Options.HideWatched;
        var recommendations = LoadRecommendationsAsync(client, today, hideWatched, ct);
        Task<IReadOnlyList<MediaItem>> views = client.ViewsAsync(ct);
        var movies = SoftPageAsync(client.ItemsAsync(moviesQuery, ct));
        var shows = SoftPageAsync(client.ItemsAsync(showsQuery, ct));
        var resume = SoftPageAsync(client.ResumeAsync(ct));
        var next = SoftPageAsync(client.NextUpAsync(null, ct));

        var libraries = await views;
        ct.ThrowIfCancellationRequested();
        _views = libraries;
        BuildNavigation();
        await Task.WhenAll(movies, resume, shows, recommendations);
        ct.ThrowIfCancellationRequested();
        var film = (await movies).Items;
        var series = (await shows).Items;
        var current = (await resume).Items;
        Page.FeaturedDay = today;
        var sample = await recommendations;
        // A partial final FnTV page can borrow from the shelves already loaded.
        var candidates = client.Server.IsFnTv && sample.Items.Count > 0
            ? sample.Items.Concat(film).Concat(series) : sample.Items;
        var picks = DailyPicks(candidates, client.Server.Recommendations, today, hideWatched);
        if (picks.Length == 0) picks = FeaturedPicks(film, series, current);
        else if (client.Server.Recommendations?.Matches(today, hideWatched) != true)
        {
            client.Server.Recommendations = new(today, hideWatched, picks.Select(i => i.Id).ToArray(), sample.TotalRecordCount);
            _app.Save();
        }
        if (picks.Length > 0) Featured(client, picks, ct);
        else if (libraries.Count == 0) Empty("媒体库为空", "请检查该账号的媒体库访问权限。", "管理媒体源", () => Navigate(Route.Sources));

        if (current.Count > 0)
            Shelf("继续观看", current.Select(i => ToTile(client, i, true)).ToList(), true,
                () => Navigate(Route.Gallery("继续观看", new(Filter: "IsResumable", Types: "Movie,Episode,Video", Sort: "DatePlayed"))));
        if (film.Count > 0)
            Shelf("最新电影", film.Select(i => ToTile(client, i)).ToList(), false,
                () => Navigate(Route.Gallery("电影", moviesQuery with { Limit = 48 })));
        if (series.Count > 0)
            Shelf("最新剧集", series.Select(i => ToTile(client, i)).ToList(), false,
                () => Navigate(Route.Gallery("剧集", showsQuery with { Limit = 48 })));
        var following = (await next).Items;
        ct.ThrowIfCancellationRequested();
        if (following.Count > 0) Shelf("接着追剧", following.Select(i => ToTile(client, i, true)).ToList(), true);
        if (libraries.Count > 0)
            Shelf("我的媒体库", libraries.Select(i => new Tile(i.Name, i.Kind,
                Artwork.Server(client, i, ArtworkType.Thumb, 520), () => OpenView(i), Glyph.Folder)).ToList(), true);
    }

    private static async Task<ItemPage> SoftPageAsync(Task<ItemPage> request)
    {
        try { return await request; }
        catch (ServiceException ex) when (!ex.Unauthorized) { return new(); }
        catch (HttpRequestException) { return new(); }
        catch (TaskCanceledException) { return new(); }
    }

    // Only the title area needs a scrim. Its end follows the last column of
    // text, including the poster on detail pages, independently of window width.
    internal sealed class SpotlightStage : Grid
    {
        internal BackdropSurface Backdrop { get; } = new();
        private readonly LinearGradientBrush _shade = new()
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point()
        };

        internal SpotlightStage(TranslateTransform rail, Image? image = null)
        {
            ClipToBounds = true;
            _shade.Transform = rail;
            if (image != null) Backdrop.Covers.Children.Add(image);
            Children.Add(Backdrop);
            var canvas = ((SolidColorBrush)ColorOf("Canvas")).Color;
            void Stop(byte opacity, double offset) =>
                _shade.GradientStops.Add(new(Color.FromArgb(opacity, canvas.R, canvas.G, canvas.B), offset));
            Stop(226, 0);
            Stop(188, .48);
            Stop(174, .8);
            Stop(36, .96);
            Stop(0, 1);
            Backdrop.Children.Add(new Border { Background = _shade, IsHitTestVisible = false });
            // Cover fractional device pixels at the foot of the clipped picture.
            Backdrop.Children.Add(new Border { Background = ColorOf("CinemaFloor"), IsHitTestVisible = false, Margin = new(0, 0, 0, -1) });
        }

        internal void ShadeThrough(double right) => _shade.EndPoint = new Point(right / .8, 0);
    }

    private Artwork? TitleLogo(EmbyClient client, MediaItem item) =>
        Options.ShowTitleArt && !SystemParameters.HighContrast
            ? Artwork.Server(client, item, ArtworkType.Logo, TitleArt.PixelWidth) : null;

    private StackPanel SpotlightText(PageContent page, SpotlightStage stage, TextBlock title, TitleArt? logo = null, Grid? slide = null)
    {
        var body = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
        title.FontWeight = FontWeights.Bold;
        title.TextWrapping = TextWrapping.Wrap;
        title.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        body.RenderTransform = RailSlide;
        bool featured = slide != null;
        if (featured) body.VerticalAlignment = VerticalAlignment.Bottom;
        void Fit(double width, double height)
        {
            width -= ExpandedInset;
            bool small = width < 920;
            body.MaxWidth = Math.Clamp(width * .51, 390, 680);
            body.Margin = featured
                ? new(ExpandedInset + PageGutter, 0, PageGutter, FeaturedCarousel.ActionsBottom(height) + 44 + 24)
                : new(ExpandedInset + PageGutter, small ? 48 : 64, PageGutter, 16);
            stage.ShadeThrough(body.Margin.Left + body.MaxWidth);
            double size = Math.Clamp(width / 24, 35, 57);
            title.FontSize = title.Text.Length > 20 ? size * .76 : size;
            title.LineHeight = Math.Ceiling(title.FontSize * 1.32);
            title.MaxHeight = title.LineHeight * 2 + 1;
            logo?.Fit(Math.Min(body.MaxWidth, size * 9.3), size * 2.04);
        }
        Fit(Shell.ActualWidth > 0 ? Shell.ActualWidth : 1290, 480);
        var container = slide ?? stage;
        page.ReflowSpotlight = () =>
        {
            if (container.ActualWidth > 0) Fit(container.ActualWidth, container.ActualHeight);
        };
        container.SizeChanged += (_, e) => { if (featured || e.WidthChanged) Fit(e.NewSize.Width, e.NewSize.Height); };
        container.Children.Add(body);
        return body;
    }

    private void Welcome()
    {
        var image = new BackdropImage();
        image.Source = new BitmapImage(new Uri("pack://application:,,,/LovisPlayer;component/Assets/Horizon.png"));
        var hero = new SpotlightStage(RailSlide, image);
        var heading = Txt("连接你的媒体库", 42, "Text", true);
        var body = SpotlightText(Page, hero, heading);
        var label = Row(new Border { Height = 2, Width = 24, CornerRadius = new(1), Background = ColorOf("Accent") }.Space(right: 12),
            Txt("私人影院", 14, "Body", true));
        body.Children.Add(label.Space(bottom: 12));
        body.Children.Add(heading);
        body.Children.Add(Txt("在这里浏览 Emby、网盘和本地影片，随时续播。", 15, "#E3E3E5", wrap: true).Space(top: 12));
        var connect = Btn("连接 Emby", () => AddEmby(), "SpotlightPlay", Glyph.Add);
        var local = Btn("打开文件", PickFiles, "Frost", Glyph.Folder).Space(left: 12);
        local.Height = 44;
        local.Padding = new(20, 8, 20, 8);
        body.Children.Add(Row(connect, local).Space(top: 24));
        AddSpotlight(new HeroBox { Child = hero });
    }

    private static async Task<ItemPage> LoadRecommendationsAsync(EmbyClient client, DateOnly day, bool hideWatched, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(3));
        try { return await SoftPageAsync(client.RecommendationsAsync(day, hideWatched, budget.Token)); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(); }
        catch (System.Text.Json.JsonException) { return new(); }
    }

    internal static MediaItem[] DailyPicks(IEnumerable<MediaItem> items, DailyRecommendations? saved, DateOnly day, bool hideWatched)
    {
        var candidates = items.Where(i => i.Type is "Movie" or "Series" && !string.IsNullOrWhiteSpace(i.Id) &&
            (!hideWatched || i.UserData?.Played != true) && EmbyClient.Artwork(i, ArtworkType.Backdrop, 1920) != null)
            .DistinctBy(i => i.Id).ToArray();
        // Ids queries need not preserve request order. Keep fresh user data and discard
        // anything no longer visible to this account, even when a server ignores filters.
        if (saved?.Matches(day, hideWatched) == true)
            return saved.Ids.Join(candidates, id => id, i => i.Id, (_, i) => i).ToArray();
        return candidates.OrderByDescending(i => i.BackdropImageTags?.Length > 0)
            .ThenBy(i => saved?.Ids?.Contains(i.Id) == true)
            .ThenByDescending(i => !string.IsNullOrWhiteSpace(i.Overview)).Take(6).ToArray();
    }

    internal static MediaItem[] FeaturedPicks(IEnumerable<MediaItem> film, IEnumerable<MediaItem> series,
        IEnumerable<MediaItem> current)
    {
        // An absent synopsis should not exclude a usable backdrop from the rotation.
        var library = film.Concat(series).ToArray();
        var picks = library.Where(i => i.BackdropImageTags?.Length > 0)
            .OrderByDescending(i => !string.IsNullOrWhiteSpace(i.Overview))
            .ThenByDescending(i => i.CommunityRating ?? 0)
            .DistinctBy(i => i.Id).Take(6).ToArray();
        if (picks.Length > 1) return picks;

        // Small libraries can reuse existing parent/poster art without another query.
        var all = picks.Concat(library).Concat(current).DistinctBy(i => i.Id).ToArray();
        var illustrated = all.Where(i => EmbyClient.Artwork(i, ArtworkType.Backdrop, 1920) != null).Take(6).ToArray();
        return illustrated.Length > 0 ? illustrated : all.Take(6).ToArray();
    }

    private void Featured(EmbyClient client, MediaItem[] items, CancellationToken ct)
    {
        var stage = new SpotlightStage(RailSlide);
        var page = Page;
        var carousel = new FeaturedCarousel(this, Scroller, page, stage, items, _app.Art,
            item => Artwork.Server(client, item, ArtworkType.Backdrop, 1920), Build,
            item => { if (item.IsSeries) Navigate(Route.Detail(item)); else PlayEmby(item); },
            item => Navigate(Route.Detail(item)), ct, item => TitleLogo(client, item));
        AddSpotlight(new HeroBox { Child = carousel });

        Grid Build(MediaItem item)
        {
            var slide = new Grid();
            var title = Txt(item.Title, 42, "Text", true);
            var logo = TitleLogo(client, item) is { } mark ? new TitleArt(title, mark, _app.Art, ct) : null;
            var body = SpotlightText(page, stage, title, logo, slide);
            var meta = new DockPanel();
            if (item.Rating != "")
                meta.Children.Add(Row(Icon(Glyph.Star, 14, "Star"), Txt(" " + item.Rating, 14, "Star", true)).Space(right: 16));
            meta.Children.Add(Txt(item.Facts, 14, "#E9E9EB", true));
            body.Children.Add(meta);
            body.Children.Add(((FrameworkElement?)logo ?? title).Space(top: 12, bottom: 8));
            if (!string.IsNullOrWhiteSpace(item.Overview))
            {
                var plot = Txt(item.Overview.ReplaceLineEndings(" "), 15, "#E3E3E5", wrap: true);
                plot.LineHeight = 24;
                plot.MaxHeight = 49;
                body.Children.Add(plot);
            }
            return slide;
        }
    }

    private void QuickStart()
    {
        Page.Children.Add(SectionHeading("快速打开"));
        var grid = new TilePanel(156, 16, 4, 12);
        grid.Children.Add(QuickAction("本地目录", "文件夹与 SMB", Glyph.Folder, () => AddFolder()));
        grid.Children.Add(QuickAction("播放链接", "网络视频与直播", Glyph.Link, OpenUrl));
        grid.Children.Add(QuickAction("网盘与 NAS", "PikPak / WebDAV", Glyph.Cloud, () => ChooseSource(true)));
        grid.Children.Add(QuickAction("播放列表", "M3U · M3U8", Glyph.List, () => AddLocation(SourceKind.Playlist)));
        Page.Children.Add(grid);
    }

    private void DisplayTestCard()
    {
        var header = SectionHeading("显示与播放");
        Page.Children.Add(header);
        var graphic = new Grid { Width = 96, Height = 56 };
        var stops = new[] { "#222223", "#39393A", "#505051", "#737375", "#A1A1A3", "#D7D7DA", "#FAFAFB" };
        var stripes = new LinearGradientBrush { StartPoint = new(0, .5), EndPoint = new(1, .5) };
        for (int i = 0; i < stops.Length; i++)
        {
            var color = ((SolidColorBrush)ColorOf(stops[i])).Color;
            stripes.GradientStops.Add(new(color, (double)i / stops.Length));
            stripes.GradientStops.Add(new(color, (double)(i + 1) / stops.Length));
        }
        graphic.Children.Add(new Border { Background = stripes, CornerRadius = new(Corners.Control) });
        var tag = Card(Txt("HDR10", 11, "Text", true), GlassKind.Badge, Corners.Small);
        tag.Padding = new(6, 2, 6, 2);
        tag.VerticalAlignment = VerticalAlignment.Bottom;
        tag.HorizontalAlignment = HorizontalAlignment.Left;
        graphic.Children.Add(tag.Space(left: 8, bottom: 8));
        var summary = Txt("检查亮度层次和渐变表现", 13, "Muted");
        _display.Bind(display =>
        {
            string status = display.HdrEnabled ? "HDR 已启用" : display.HdrSupported ? "系统 HDR 已关闭" : "当前输出 SDR";
            summary.Text = display.Detected ? Format.Join(display.Name, status,
                display.BitsPerColor > 0 ? $"{display.BitsPerColor} bit" : "") : "检查亮度层次和渐变表现";
        });
        var info = Column(Txt("HDR10 测试片", 16, "Text", true), summary.Space(top: 4));
        info.VerticalAlignment = VerticalAlignment.Center;
        var leading = new DockPanel();
        leading.Children.Add(graphic.Space(right: 16));
        leading.Children.Add(info);
        var play = Btn("播放测试片", PlayTest, "Frost", Glyph.PlaySolid);
        play.VerticalAlignment = VerticalAlignment.Center;
        var card = Card(Sides(leading, play), padding: 16);
        Page.Children.Add(card);
    }

    private static Button QuickAction(string title, string description, string icon, Action action)
    {
        var shape = Icon(icon, 22, "Body");
        shape.Width = 28;
        var labels = Column(Txt(title, 15, "Text", true), Txt(description, 12.5, "Muted").Space(top: 4));
        labels.VerticalAlignment = VerticalAlignment.Center;
        var content = new DockPanel();
        content.Children.Add(shape.Space(right: 12));
        content.Children.Add(labels);
        content.VerticalAlignment = VerticalAlignment.Center;
        var body = new LiquidGlass { Kind = GlassKind.Subtle, Radius = Corners.Panel };
        body.Children.Add(content.Space(16, 16, 12, 16));
        var button = LinkTo(body, title, action);
        return button;
    }

    private Tile ToTile(EmbyClient client, MediaItem item, bool wide = false)
    {
        var art = Artwork.Server(client, item, wide ? ArtworkType.Thumb : ArtworkType.Poster, wide ? 560 : 380);
        var subtitle = wide && item.Resume > 0 && item.Seconds > item.Resume
            ? Format.Join(item.IsEpisode ? null : item.Year, $"剩余 {Format.Duration(item.Seconds - item.Resume)}")
            : wide && item.IsEpisode ? item.Name == item.Title ? Format.Join(item.EpisodeNumber, Format.Duration(item.Seconds)) : item.Name
            : item.Brief;
        string badge = wide && item.IsEpisode && item.IndexNumber.HasValue ? item.EpisodeNumber :
            string.Join(" ", new[] { item.Video?.Resolution, item.Video?.Hdr }.Where(s => !string.IsNullOrEmpty(s)));
        return new(item.Title, subtitle, art, () => OpenMedia(item),
            item.IsSeries ? Glyph.Series : Glyph.Video, badge, wide ? "" : item.Rating, item.Percent, item.UserData?.Played == true,
            item.IsVideo && item.Type != "Movie" ? () => PlayEmby(item) : null,
            item.Type is "Series" or "Season" or "Episode" ? null : TitleLogo(client, item));
    }

    private void OpenMedia(MediaItem item)
    {
        if (item.IsVideo || item.IsSeries) Navigate(Route.Detail(item));
        else if (item.Type == "Season" && item.SeriesId != null)
            Navigate(new(Section.Detail, item.SeriesName ?? item.Name, item.SeriesId, Season: item.Id));
        else if (item.IsFolder || item.Type == "BoxSet")
            Navigate(Route.Gallery(item.Name, new(Parent: item.Id, Recursive: false, Sort: "SortName", Ascending: true)));
        else Toast("不支持该媒体类型。");
    }

    private FrameworkElement SectionHeading(string title, UIElement? action = null)
    {
        var text = Txt(title, 20, "Text", true);
        if (action != null) action.RenderTransform = _counterSlide;
        FrameworkElement header = action != null ? Sides(text, action) : text;
        header.MinHeight = 32;
        return header.Space(top: 24, bottom: 12);
    }

    private void Shelf(string title, IReadOnlyList<Tile> items, bool wide = false, Action? more = null)
    {
        if (items.Count == 0) return;
        var ct = PageToken;
        var strip = new HorizontalShelf(items.Count, i => Poster.Create(items[i], _app.Art, ct, wide),
            wide ? 220 : Options.PosterWidth, wheel: false);
        var action = more == null ? null : Btn("查看全部", more, "InlineAction");
        if (action != null)
        {
            action.FontSize = 13;
            action.Content = Row(Txt("查看全部", 13, "Body"), Icon(Glyph.Right, 11, "Body").Space(left: 8));
        }
        Page.Children.Add(SectionHeading(title, action));
        Page.Children.Add(strip);
    }

    private void Empty(string title, string detail, string? action = null, Action? click = null, string glyph = Glyph.Library)
    {
        var content = Column(Icon(glyph, 34, "Muted"), Txt(title, 20, "Text", true).Space(top: 16),
            Txt(detail, 14, "Muted", wrap: true).Space(top: 8));
        if (click != null && action != null) content.Children.Add(Btn(action, click, "Primary").Space(top: 24));
        foreach (FrameworkElement child in content.Children) child.HorizontalAlignment = HorizontalAlignment.Center;
        content.MaxWidth = 460;
        content.HorizontalAlignment = HorizontalAlignment.Center;
        Page.Children.Add(content.Space(24, 96, 24, 96));
    }
}
