using System.Windows.Automation;

namespace LovisPlayer.Desktop;

// The detail response and season response contain separate objects for the same episode.
// Resolve the selected file by item ID, never by card position or object identity.
internal readonly record struct DetailSelection(string? TargetId, string? VersionId, bool Pinned, StreamSelection Streams);

internal sealed class DetailPlayback(MediaItem item, Action<MediaItem, bool, string?, IReadOnlyList<MediaItem>, StreamSelection> play)
{
    public DetailPlayback(MediaItem item, Action<MediaItem, bool, string?, IReadOnlyList<MediaItem>> play)
        : this(item, (target, restart, version, queue, _) => play(target, restart, version, queue)) { }

    private MediaSource? _selected;
    private bool _pinned;
    private readonly Dictionary<string, (WatchEdit Edit, int Sequence)> _marked = [];
    private int _sequence;
    public event Action? SelectionChanged;
    public event Action? WatchChanged;
    public Func<MediaItem, string?, bool?>? PendingMark { get; init; }
    public string? RowSeasonId { get; set; }
    public Action? ChooseTarget { private get; set; }
    public string? TargetId { get; private set; } = item.Id;
    public StreamSelection Streams { get; private set; }
    public DetailSelection Selection => new(TargetId, _pinned || Streams.RequiresSource ? _selected?.Id : null, _pinned, Streams);

    public bool Played(MediaItem episode) => PendingMark?.Invoke(episode, RowSeasonId) ?? episode.UserData?.Played == true;
    public double Resume(MediaItem episode) => PendingMark?.Invoke(episode, RowSeasonId) != null ? 0 : episode.Resume;
    public bool SeasonEdited => RowSeasonId != null && _marked.TryGetValue(RowSeasonId, out var mark) && mark.Edit.WholeSeason;

    // Detail headers and virtualized rows receive different copies of the same
    // episode. Reconcile only successful edits, including rows that arrive late.
    public void ApplyEdits(IReadOnlyList<MediaItem> episodes)
    {
        if (_marked.Count == 0) return;
        if (item.IsEpisode) ApplyEdits(item);
        foreach (var episode in episodes) ApplyEdits(episode);
    }

    private void ApplyEdits(MediaItem episode)
    {
        // A later episode edit overrides its season, and a later season edit
        // supersedes any single-episode exceptions. Keep just the last of each.
        _marked.TryGetValue(episode.Id, out var latest);
        if ((episode.SeasonId ?? RowSeasonId) is { Length: > 0 } season)
        {
            if (_marked.TryGetValue(season, out var whole) && whole.Edit.WholeSeason && whole.Sequence > latest.Sequence)
                latest = whole;
        }
        else
        {
            foreach (var mark in _marked.Values)
                if (mark.Sequence > latest.Sequence && mark.Edit.Affects(episode, null)) latest = mark;
        }
        if (latest.Sequence == 0) return;
        ApplyWatchState(episode, latest.Edit.Played);
    }

    private static void ApplyWatchState(MediaItem target, bool played)
    {
        var state = target.UserData ??= new();
        state.Played = played;
        state.PlaybackPositionTicks = 0;
    }

    public void ConfirmVideoWatch(bool played)
    {
        ApplyWatchState(item, played);
        ChooseTarget?.Invoke();
    }

    public void OnWatchChanged(WatchEdit changed, bool saved)
    {
        if (item.Id != changed.Id &&
            (changed.SeriesId == null || changed.SeriesId != (item.IsSeries ? item.Id : item.SeriesId)) &&
            (changed.SeasonId == null || changed.SeasonId != (item.SeasonId ?? RowSeasonId))) return;
        if (saved)
        {
            _marked[changed.Id] = (changed, ++_sequence);
            if (item.IsEpisode) ApplyEdits(item);
        }
        ChooseTarget?.Invoke();
        WatchChanged?.Invoke();
    }

    public void SetTarget(MediaItem? target)
    {
        if (TargetId == target?.Id) return;
        TargetId = target?.Id;
        Select(null, false);
    }

    public void Select(MediaSource? source, bool pinned = true, StreamSelection streams = default)
    {
        _pinned = pinned;
        if (_selected == source && Streams == streams) return;
        _selected = source;
        Streams = streams;
        SelectionChanged?.Invoke();
    }

    public MediaSource? SourceFor(MediaItem target) => target.Id == TargetId ? _selected : null;

    public double SecondsFor(MediaItem target)
    {
        if (SourceFor(target)?.RunTimeTicks is long ticks && ticks > 0) return ticks / (double)TimeSpan.TicksPerSecond;
        return target.Id == item.Id && item.Seconds > 0 ? item.Seconds : target.Seconds;
    }

    public void Start(MediaItem target, IReadOnlyList<MediaItem> queue, bool restart = false)
    {
        var selection = target.Id == TargetId ? Selection : default;
        // Match the visible Play action during a watch edit. The player's
        // fresh item request can still see the old server position.
        restart |= target.IsEpisode && PendingMark?.Invoke(target, RowSeasonId) != null;
        play(target, restart, selection.VersionId, queue, selection.Streams);
    }
}

public partial class MainWindow
{
    private async Task DetailsAsync(Route route, CancellationToken ct)
    {
        if (Emby is not { } client || route.Id == null) { Navigate(Route.Home); return; }
        // An older HTTP response can finish after a watch edit from the page
        // we just left. Capture confirmed writes until this header is attached.
        var earlyEdits = new List<WatchEdit>();
        Page.EpisodeWatchChanged = (edit, saved) => { if (saved) earlyEdits.Add(edit); };
        var item = await client.ItemAsync(route.Id, ct);
        ct.ThrowIfCancellationRequested();
        var similar = SoftPageAsync(client.SimilarAsync(item.SeriesId ?? item.Id, ct));
        // Let the artwork and actions render while the season request is in flight.
        var header = DetailHeader(item, client, ct);
        if (item.IsSeries || item.IsEpisode)
            foreach (var edit in earlyEdits) header.Playback.OnWatchChanged(edit, true);
        if (item.IsVideo)
        {
            header.SetTarget(item, []);
            header.Playback.ChooseTarget = () => header.SetTarget(item, []);
        }
        string? series = item.IsSeries ? item.Id : item.SeriesId;
        if (!string.IsNullOrEmpty(series))
        {
            try { await EpisodeRowAsync(client, series, route.Season, item, header, ct); }
            catch (Exception error) when (!ct.IsCancellationRequested &&
                error is HttpRequestException or ServiceException { Unauthorized: false } or TaskCanceledException)
            {
                Page.Children.Add(SectionHeading("选集", Btn("重试", Refresh, "InlineAction", Glyph.Refresh)));
                Page.Children.Add(Txt(Failure(error), 14, "Muted", wrap: true));
            }
            ct.ThrowIfCancellationRequested();
        }
        ShowCast(item, client, ct);
        var more = await similar;
        ct.ThrowIfCancellationRequested();
        Shelf("相关推荐", more.Items.Where(i => i.IsVideo || i.IsSeries).Select(i => ToTile(client, i)).ToList(), false);
    }

    private void ShowCast(MediaItem item, EmbyClient client, CancellationToken ct)
    {
        if (item.People is not { Length: > 0 }) return;
        var people = item.People.Where(p => p?.Type is "Director" or "Actor" && !string.IsNullOrWhiteSpace(p.Name))
            .DistinctBy(p => string.IsNullOrWhiteSpace(p.Id) ? p.Name : p.Id).ToList();
        if (people.Count == 0) return;
        var cast = new TilePanel(124, 16, 8, 16);
        bool expanded = false;
        Button? expand = null;
        if (people.Count > 6)
        {
            expand = Btn($"全部 {people.Count} 人", () =>
            {
                expanded = !expanded;
                expand!.Content = expanded ? "收起" : $"全部 {people.Count} 人";
                AutomationProperties.SetName(expand, (string)expand.Content);
                if (expanded)
                    foreach (var person in people.Skip(6)) AddPerson(person);
                else cast.Children.RemoveRange(6, cast.Children.Count - 6);
            }, "InlineAction");
        }
        Page.Children.Add(SectionHeading("演职员", expand));
        foreach (var person in people.Take(6)) AddPerson(person);
        Page.Children.Add(cast);

        void AddPerson(Person person)
        {
            var avatar = new Grid
            {
                Width = 76,
                Height = 76,
                Background = ColorOf("Lift"),
                HorizontalAlignment = HorizontalAlignment.Center
            }.Rounded(38);
            avatar.Children.Add(Icon(Glyph.User, 24, "Muted"));
            if (!string.IsNullOrEmpty(person.Id) && !string.IsNullOrEmpty(person.PrimaryImageTag))
            {
                var image = Poster.Cover();
                avatar.Children.Add(image);
                Poster.WhenNearViewport(image, Artwork.Server(client, new(person.Id, "Primary", person.PrimaryImageTag, 180))!, _app.Art, ct);
            }
            var name = Txt(person.Name, 14, "Body", true);
            var role = Txt(person.Type == "Director" ? "导演" : string.IsNullOrWhiteSpace(person.Role) ? "演员" : person.Role, 12, "Muted");
            name.TextAlignment = role.TextAlignment = TextAlignment.Center;
            var actor = Column(avatar, name.Space(top: 8), role.Space(top: 4)).Space(4, 4, 4, 4);
            string label = $"查看{person.Name}的作品";
            var button = LinkTo(actor, label, () => Navigate(Route.Gallery(person.Name,
                new(Types: "Movie,Series", Sort: "ProductionYear", PersonId: string.IsNullOrWhiteSpace(person.Id) ? null : person.Id,
                    PersonName: person.Name))));
            AutomationProperties.SetHelpText(button, role.Text);
            button.MouseEnter += (_, _) => name.Foreground = ColorOf("Text");
            button.MouseLeave += (_, _) => name.Foreground = ColorOf("Body");
            cast.Children.Add(button);
        }
    }

    private sealed record DetailActions(Action<bool> SetBusy, DetailPlayback Playback,
        Action<MediaItem?, IReadOnlyList<MediaItem>> SetTarget);

    private DetailActions DetailHeader(MediaItem item, EmbyClient client, CancellationToken ct)
    {
        var art = new BackdropImage();
        var stage = new SpotlightStage(RailSlide, art);
        _ = Poster.LoadAsync(art, Artwork.Server(client, item, ArtworkType.Backdrop, 1920), _app.Art, ct);

        var layout = new Grid { VerticalAlignment = VerticalAlignment.Center, RenderTransform = RailSlide };
        layout.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        layout.ColumnDefinitions.Add(new());
        var artwork = new Grid { Background = ColorOf("Lift") }.Rounded(Corners.Panel);
        artwork.Children.Add(Icon(item.IsSeries ? Glyph.Series : Glyph.Movie, 32, "Muted"));
        var poster = Poster.Cover();
        RenderOptions.SetBitmapScalingMode(poster, BitmapScalingMode.HighQuality);
        artwork.Children.Add(poster);
        artwork.VerticalAlignment = VerticalAlignment.Center;
        layout.Children.Add(artwork);
        _ = Poster.LoadAsync(poster, Artwork.Server(client, item, ArtworkType.Poster, 480), _app.Art, ct);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
        Grid.SetColumn(text, 1);
        layout.Children.Add(text);
        stage.Children.Add(layout);
        AddSpotlight(stage);

        var facts = new DockPanel();
        if (item.Rating.Length > 0)
            facts.Children.Add(Row(Icon(Glyph.Star, 12, "Star").Space(right: 4), Txt(item.Rating, 14, "Text", true)).Space(right: 16));
        var description = Txt(item.Facts, 14, "Body");
        facts.Children.Add(description);
        text.Children.Add(facts);
        var title = Txt(item.Title, 32, "Text", true, true);
        title.FontWeight = FontWeights.Bold;
        title.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        var logo = TitleLogo(client, item) is { } mark ? new TitleArt(title, mark, _app.Art, ct) : null;
        text.Children.Add(((FrameworkElement?)logo ?? title).Space(top: 8, bottom: logo != null ? 4 : 0));
        var second = item.IsEpisode ? Format.Join(item.EpisodeNumber, item.Name) : item.OriginalTitle;
        if (!string.IsNullOrWhiteSpace(second) && second != item.Title)
            text.Children.Add(Txt(second, 16, "Body").Space(top: 4));

        void Fit(double width)
        {
            width -= ExpandedInset;
            bool compact = width < 855;
            var inset = PageInset;
            layout.Margin = new(ExpandedInset + inset.Left, 84, inset.Right, 24);
            artwork.Width = compact ? 132 : Math.Clamp(Math.Round(width * .04) * 4, 144, 192);
            artwork.Height = artwork.Width * 1.5;
            text.Margin = new(compact ? 24 : 32, 0, 0, 0);
            text.Width = text.MaxWidth = Math.Clamp(width * .49, 412, 608);
            stage.ShadeThrough(layout.Margin.Left + artwork.Width + text.Margin.Left + text.MaxWidth);
            title.FontSize = (compact ? 28 : width > 1220 ? 36 : 32) - (title.Text.Length > 20 ? 4 : 0);
            title.LineHeight = Math.Ceiling(title.FontSize * 1.32);
            title.MaxHeight = 2 * title.LineHeight + 1;
            logo?.Fit(title.FontSize * 9.5, title.FontSize * 2.04);
            stage.MinHeight = Math.Clamp(width * .34 + 56, 340, 476);
        }
        Fit(Scroller.ViewportWidth > 0 ? Scroller.ViewportWidth : Math.Max(852, ActualWidth));
        Page.ReflowSpotlight = () => { if (stage.ActualWidth > 0) Fit(stage.ActualWidth); };
        stage.SizeChanged += (_, e) => { if (e.WidthChanged) Fit(e.NewSize.Width); };

        var playback = new DetailPlayback(item, PlayEmby)
        {
            PendingMark = (episode, season) => PendingMark(client, episode, season)
        };
        Page.EpisodeWatchChanged = item.IsEpisode || item.IsSeries ? playback.OnWatchChanged : null;
        var badges = new WrapPanel();
        text.Children.Add(badges.Space(top: 12));
        void ShowFile()
        {
            badges.Children.Clear();
            var f = MediaFileFacts.From(item, playback.SourceFor(item), playback.Streams.AudioIndex);
            double seconds = playback.SecondsFor(item);
            description.Text = seconds == item.Seconds ? item.Facts : Format.Join(item.Kind, item.Year, Format.Duration(seconds),
                item.Genres == null ? null : string.Join(" / ", item.Genres.Take(3)));
            foreach (string label in new[] { f.Resolution, f.Range, $"{f.Codec} {f.Depth}".Trim(), f.Audio, $"{f.Container} {f.Size}".Trim() })
            {
                if (label.Length == 0) continue;
                var badge = Pill(label, GlassKind.Inset);
                badges.Children.Add(badge.Space(right: 8, bottom: 4));
            }
            badges.Visibility = badges.Children.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        if (!string.IsNullOrWhiteSpace(item.Overview))
        {
            var plot = Txt(item.Overview.ReplaceLineEndings(" "), 14, "#E4E4E5", wrap: true);
            plot.LineHeight = 24;
            plot.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            plot.MaxHeight = 3 * plot.LineHeight;
            plot.Cursor = Cursors.Hand;
            plot.Focusable = true;
            AutomationProperties.SetHelpText(plot, "按 Enter 或空格展开或收起简介");
            void TogglePlot() => plot.MaxHeight = double.IsInfinity(plot.MaxHeight) ? 3 * plot.LineHeight : double.PositiveInfinity;
            plot.MouseLeftButtonUp += (_, _) => TogglePlot();
            plot.KeyDown += (_, e) =>
            {
                if (e.Key is not (Key.Enter or Key.Space)) return;
                e.Handled = true;
                if (!e.IsRepeat) TogglePlot();
            };
            text.Children.Add(plot.Space(top: 8));
        }

        var pickers = new DetailPickers(Page, playback, Options, ClaimVisiblePage, client.Server, _app.Save);
        // The season and the target episode arrive after the title. Reserve
        // the one-row controls so neither response moves the favourite button.
        FrameworkElement controls = item.IsSeries ? new Border { Height = 54, Child = pickers } : pickers;
        text.Children.Add(controls.Space(top: 12));
        if (item.IsVideo)
        {
            playback.SelectionChanged += ShowFile;
            ShowFile();
        }
        else badges.Visibility = Visibility.Collapsed;

        var actions = new WrapPanel();
        // A slow season response must not move the favourite button under the pointer.
        // Keep the series action in a stable slot and append an optional restart after it.
        var transport = new Border();
        var replay = new Border();
        Button? waiting = null;
        if (item.IsSeries)
        {
            transport.Width = 180;
            waiting = Btn("选集播放", () => { }, "SpotlightPlay", Glyph.PlaySolid);
            waiting.IsEnabled = false;
            transport.Child = waiting.Space(right: 8, bottom: 4);
        }
        actions.Children.Add(transport);
        if (!item.IsSeries) actions.Children.Add(replay);
        var state = item.UserData ??= new();
        void AddStateButton(bool favorite)
        {
            Button? button = null;
            void Label()
            {
                bool active = favorite ? state.IsFavorite : playback.Played(item);
                button!.Content = Icon(favorite ? active ? Glyph.HeartFill : Glyph.Heart : active ? Glyph.CheckCircle : Glyph.Check,
                    16, active ? "BrandAccent" : "Text");
                button.ToolTip = favorite ? active ? "取消收藏" : "添加收藏" : active ? "标记为未观看" : "标记为已观看";
                AutomationProperties.SetHelpText(button, (string)button.ToolTip);
                if (!favorite && item.IsEpisode)
                    button.IsEnabled = !IsMarking(client, WatchEdit.Episode(item, active, playback.RowSeasonId));
            }
            async Task Toggle()
            {
                if (!button!.IsEnabled || ct.IsCancellationRequested) return;
                ClaimVisiblePage();
                bool active = !(favorite ? state.IsFavorite : state.Played);
                button.IsEnabled = false;
                try
                {
                    if (favorite) await client.SetFavoriteAsync(item.Id, active, ct);
                    else if (item.IsEpisode)
                    {
                        if (!await MarkWatchedAsync(client, WatchEdit.Episode(item, active, playback.RowSeasonId))) return;
                    }
                    else await client.SetPlayedAsync(item.Id, active, ct);
                    ct.ThrowIfCancellationRequested();
                    if (favorite || !item.IsEpisode)
                    {
                        if (favorite) state.IsFavorite = active;
                        else playback.ConfirmVideoWatch(active);
                        Label();
                        InvalidatePages();
                    }
                    if (button.IsLoaded)
                        Toast(favorite ? active ? "已添加到收藏" : "已取消收藏" : active ? "已看完" : "已标记为未观看");
                }
                finally
                {
                    if (!favorite && item.IsEpisode) Label();
                    else button.IsEnabled = true;
                }
            }
            button = Btn(favorite ? "收藏" : "观看状态", () => _ = GuardAsync(Toggle), "Frost");
            button.Padding = new(0);
            button.Width = button.Height = 44;
            Label();
            if (!favorite && item.IsEpisode) playback.WatchChanged += Label;
            actions.Children.Add(button.Space(right: 8, bottom: 4));
        }
        if (!client.Server.IsFnTv) AddStateButton(true);
        if (item.IsSeries) actions.Children.Add(replay);
        if (item.IsVideo && !client.Server.IsFnTv) AddStateButton(false);
        text.Children.Add(actions.Space(top: 16));

        MediaItem? target = null;
        double lastResume = 0;
        IReadOnlyList<MediaItem> queue = [];
        return new(busy => transport.IsEnabled = replay.IsEnabled = pickers.IsEnabled = !busy, playback, (start, episodes) =>
        {
            // The episode can be played before its siblings arrive. Keep the same
            // controls so updating the queue preserves focus and mouse capture.
            queue = episodes;
            double resume = start != null ? playback.Resume(start) : 0;
            if (ReferenceEquals(target, start) && lastResume == resume) return;
            lastResume = resume;
            bool changed = !ReferenceEquals(target, start);
            target = start;
            if (changed) pickers.SetTarget(start, item.IsSeries ? client : null, ct);
            replay.Child = null;
            if (start == null)
            {
                transport.Child = waiting;
                return;
            }
            string action = item.IsSeries ? $"{(resume > 0 ? "继续" : "播放")} {start.EpisodeNumber}" :
                resume > 0 ? $"继续 {Format.Time(resume)}" : "立即播放";
            var play = Btn(action, () => playback.Start(start, queue), "SpotlightPlay", Glyph.PlaySolid);
            transport.Child = play.Space(right: 8, bottom: 4);
            if (resume <= 0) return;
            var restart = Btn("从头播放", () => playback.Start(start, queue, true), "Frost", Glyph.Refresh);
            restart.Height = 44;
            replay.Child = restart.Space(right: 8, bottom: 4);
        });
    }
}
