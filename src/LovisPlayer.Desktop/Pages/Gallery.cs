using System.Windows.Automation;

namespace LovisPlayer.Desktop;

public partial class MainWindow
{
    private async Task GalleryAsync(Route route, CancellationToken ct)
    {
        if (Emby is not { } client || route.Query is not { } query)
        {
            Empty("连接 Emby 查看媒体库", "添加服务器后，即可搜索电影、追剧或查看收藏。", "连接 Emby", () => AddEmby(), Glyph.Heart);
            return;
        }
        int limit = query.Limit;
        var editsDuringLoad = new List<WatchEdit>();
        Page.EpisodeWatchChanged = (edit, saved) => { if (saved) editsDuringLoad.Add(edit); };
        var page = await client.ItemsAsync(query with { Start = route.PageIndex * limit }, ct);
        ct.ThrowIfCancellationRequested();
        // Watched filters and recent-play sorting can move an off-page item
        // into the result. Other lists only need updating for a matching tile.
        bool mayReorder = (query.Types == null || query.Types.Contains("Series") || query.Types.Contains("Episode")) &&
            (query.Filter is "IsPlayed" or "IsUnplayed" or "IsResumable" || query.Sort == "DatePlayed");
        bool Affected(WatchEdit edit) => mayReorder || page.Items.Any(edit.AffectsTile);
        ObserveWatchList(Affected);
        if (editsDuringLoad.Any(Affected)) Page.ProgressOutdated = true;
        var fields = new[] { "DateCreated", "SortName", "ProductionYear", "CommunityRating", "DatePlayed", "Runtime" };
        var controls = Row();
        void Update(LibraryQuery updated) => Navigate(route with { Query = updated, PageIndex = 0 }, true);
        if (route.Kind == Section.Gallery && query.Filter != "IsResumable")
        {
            var genres = new ContentControl();
            var years = new ContentControl();
            controls.Children.Add(genres);
            controls.Children.Add(years);
            _ = LoadFiltersAsync(client, query, genres, years, Update, ct);
            var filters = new[] { null, "IsUnplayed", "IsPlayed", "IsFavorite" };
            controls.Children.Add(Choices(["全部状态", "未观看", "已看完", "已收藏"],
                Math.Max(0, Array.IndexOf(filters, query.Filter)), index => Update(query with { Filter = filters[index] }), 116).Space(right: 8));
        }
        if (!client.Server.IsFnTv)
            controls.Children.Add(Choices(["入库时间", "标题", "上映年份", "评分", "最近播放", "片长"],
                Math.Max(0, Array.IndexOf(fields, query.Sort)), index => Update(query with { Sort = fields[index], Ascending = index == 1 }), 116));
        if (!client.Server.IsFnTv || query.Filter != "IsResumable")
            controls.Children.Add(Symbol(query.Ascending ? "\uE74A" : "\uE74B", query.Ascending ? "升序" : "降序",
                () => Update(query with { Ascending = !query.Ascending }), standalone: true).Space(left: 8));

        string header = route.Kind == Section.Search ? $"“{route.Keyword}”" : route.Title;
        Page.Children.Add(PageHeading(header, $"{page.TotalRecordCount:N0} 项", controls));
        if (page.Items.Count == 0)
        {
            if (route.PageIndex > 0) Navigate(route with { PageIndex = 0 }, true);
            else if (route.Kind == Section.Favorites) Empty("还没有收藏",
                client.Server.IsFnTv ? "在飞牛影视中收藏影片后，刷新此页即可查看。" : "在影片详情中点击爱心，即可在这里找到它。",
                "回到首页", () => Navigate(Route.Home), Glyph.Heart);
            else if (query.Genre != null || query.Year != null || query.Filter is "IsPlayed" or "IsUnplayed" or "IsFavorite")
                Empty("没有符合条件的影片", "可以放宽类型、年份或观看状态。", "清除筛选",
                    () => Update(query with { Genre = null, GenreId = null, Year = null, Filter = null }), Glyph.Search);
            else Empty("没有找到影片", "试试其他关键词或筛选条件。", glyph: Glyph.Search);
            return;
        }
        // FnTV supplies landscape episode stills for Continue Watching, just like the home shelf.
        bool wide = client.Server.IsFnTv && query.Filter == "IsResumable";
        var grid = new TilePanel(wide ? Math.Max(220, Options.PosterWidth) : Options.PosterWidth) { IsPosterWall = true };
        foreach (var item in page.Items)
            grid.Children.Add(Poster.Create(ToTile(client, item, wide), _app.Art, ct, wide));
        Page.Children.Add(grid);
        Pagination(route, page.TotalRecordCount, limit);
    }

    private static async Task LoadFiltersAsync(EmbyClient client, LibraryQuery query, ContentControl genreSlot, ContentControl yearSlot,
        Action<LibraryQuery> update, CancellationToken ct)
    {
        LibraryFilters? response = null;
        try { response = await client.FiltersAsync(query, ct); }
        catch (Exception e) when (e is ServiceException or HttpRequestException or OperationCanceledException or
            System.Text.Json.JsonException or IOException)
        { }
        if (ct.IsCancellationRequested) return;
        // Preserve an active filter even if the server can't list all possible values.
        var genres = (response?.Genres ?? []).ToList();
        if (query.Genre != null && !genres.Any(g => g.Name == query.Genre)) genres.Insert(0, new(query.Genre, query.GenreId));
        if (genres.Count > 0)
        {
            var genre = Choices(genres.Select(g => g.Name).Prepend("全部类型"), genres.FindIndex(g => g.Name == query.Genre) + 1,
                i => update(query with { Genre = i == 0 ? null : genres[i - 1].Name, GenreId = i == 0 ? null : genres[i - 1].Id }), 114);
            AutomationProperties.SetName(genre, "类型筛选");
            genreSlot.Content = genre.Space(right: 8);
        }
        var years = (response?.Years ?? []).ToList();
        if (query.Year.HasValue && !years.Contains(query.Year.Value)) years.Insert(0, query.Year.Value);
        if (years.Count > 0)
        {
            var year = Choices(years.Select(y => y.ToString()).Prepend("全部年份"), query.Year == null ? 0 : years.IndexOf(query.Year.Value) + 1,
                i => update(query with { Year = i == 0 ? null : years[i - 1] }), 110);
            AutomationProperties.SetName(year, "年份筛选");
            yearSlot.Content = year.Space(right: 8);
        }
    }

    private FrameworkElement PageHeading(string heading, string? description = null, UIElement? controls = null)
    {
        var title = Txt(heading, 26, "Text", true);
        FrameworkElement left = description == null ? title : Column(title, Txt(description, 13, "Muted").Space(top: 4));
        if (controls != null)
        {
            // The toolbar stays anchored to the right edge. Keep a long gallery
            // title inside the moving space left of it without remeasuring text.
            controls.RenderTransform = _counterSlide;
            var clip = new RectangleGeometry { Transform = _counterSlide };
            left.Clip = clip;
            left.SizeChanged += (_, e) => clip.Rect = new Rect(-ExpandedInset, -2,
                e.NewSize.Width + ExpandedInset, e.NewSize.Height + 4);
        }
        FrameworkElement line = controls == null ? left : Sides(left, controls);
        return line.Space(top: 8, bottom: 24);
    }

    private void Pagination(Route route, int count, int pageSize)
    {
        int total = (int)Math.Ceiling(count / (double)pageSize);
        if (total <= 1) return;
        int page = route.PageIndex;
        void Jump(int index) => Navigate(route with { PageIndex = index }, true);
        var prev = Symbol(Glyph.Left, "上一页", () => Jump(page - 1));
        prev.IsEnabled = page > 0;
        var next = Symbol(Glyph.Right, "下一页", () => Jump(page + 1));
        next.IsEnabled = page + 1 < total;
        var list = Row(prev);
        int last = -1;
        foreach (int index in new[] { 0, page - 2, page - 1, page, page + 1, page + 2, total - 1 }
            .Where(i => i >= 0 && i < total).Distinct().Order())
        {
            if (index - last > 1) list.Children.Add(Txt("…", 13, "Muted").Space(8, 0, 8));
            var item = Btn((index + 1).ToString(), () => Jump(index), index == page ? "Primary" : "Quiet");
            item.Padding = new Thickness(10, 4, 10, 4);
            item.MinWidth = 34;
            list.Children.Add(item.Space(4, 0, 4));
            last = index;
        }
        list.Children.Add(next);
        Page.Children.Add(Toolbar(list, HorizontalAlignment.Center).Space(top: 28));
    }
}
