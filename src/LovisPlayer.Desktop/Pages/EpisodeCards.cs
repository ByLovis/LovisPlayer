using System.Windows.Automation;

namespace LovisPlayer.Desktop;

public partial class MainWindow
{
    private async Task EpisodeRowAsync(EmbyClient client, string series, string? requestedSeason, MediaItem item,
        DetailActions header, CancellationToken ct)
    {
        var owner = Page;
        var seasonsTask = SoftPageAsync(client.SeasonsAsync(series, ct));
        bool fnSeries = client.Server.IsFnTv && item.IsSeries;
        bool serverResume = fnSeries && Options.ReportProgress;
        var localProgress = fnSeries && !Options.ReportProgress
            ? Options.History.Where(h => h.SourceId == client.Server.Key && h.Resume > 0).ToArray() : null;
        var nextTask = SoftPageAsync(serverResume ? client.ResumeAsync(ct) : client.NextUpAsync(series, ct));
        var selected = requestedSeason ?? item.SeasonId;
        var known = !string.IsNullOrEmpty(selected) ? client.EpisodesAsync(series, selected, ct) : null;
        if (known != null) await Task.WhenAll(seasonsTask, nextTask, known);
        else await Task.WhenAll(seasonsTask, nextTask);
        ct.ThrowIfCancellationRequested();

        var seasons = (await seasonsTask).Items.Where(s => s is { Id.Length: > 0 } && (s.SeriesId == null || s.SeriesId == series))
            .DistinctBy(s => s.Id).ToList();
        var next = (await nextTask).Items.FirstOrDefault(e => e?.SeriesId == series ||
            (serverResume && e?.SeasonId != null && seasons.Any(s => s.Id == e.SeasonId)));
        if (known == null)
        {
            selected = item.IsEpisode && item.ParentIndexNumber.HasValue
                ? seasons.FirstOrDefault(s => s.IndexNumber == item.ParentIndexNumber)?.Id : null;
            // Local history is newest first. Resolve the season before loading its episodes.
            var resumeSeason = localProgress?.FirstOrDefault(h => h.SeriesId == series)?.SeasonId ?? next?.SeasonId;
            if (selected == null && resumeSeason is { Length: > 0 } upcoming &&
                (seasons.Count == 0 || seasons.Any(s => s.Id == upcoming))) selected = upcoming;
            selected ??= seasons.FirstOrDefault(s => s.IndexNumber > 0 && s.UserData?.Played != true)?.Id ??
                seasons.FirstOrDefault(s => s.IndexNumber > 0)?.Id ?? seasons.FirstOrDefault()?.Id;
        }
        var result = await (known ?? client.EpisodesAsync(series, selected, ct));
        ct.ThrowIfCancellationRequested();

        int committed = Math.Max(0, seasons.FindIndex(s => s.Id == selected));
        var info = Row();
        var loading = Txt("正在加载…", 13, "Muted").Space(right: 16);
        loading.Visibility = Visibility.Collapsed;
        var actions = Row(info, loading);
        var row = new Border();
        ComboBox? picker = null;
        CancellationTokenSource? pending = null;
        MediaItem? currentSeason = null;
        var watched = SeasonCommand(true);
        var unwatched = SeasonCommand(false);
        var marks = Toolbar(Row(watched, unwatched), HorizontalAlignment.Right).Space(right: 8);
        watched.Click += (_, _) => _ = GuardAsync(() => SetSeasonAsync(true));
        unwatched.Click += (_, _) => _ = GuardAsync(() => SetSeasonAsync(false));
        AutomationProperties.SetName(marks, "整季观看状态");
        actions.Children.Add(marks);
        if (seasons.Count > 0)
        {
            picker = Choices(seasons.Select(s => s.Name), committed, i => _ = GuardAsync(() => SelectAsync(i)), 144);
            AutomationProperties.SetName(picker, "选择季");
            actions.Children.Add(picker);
            row.Unloaded += (_, _) => CancelSelection();
        }
        owner.Children.Add(SectionHeading("选集", actions));
        owner.Children.Add(row);
        Show(result, selected);

        void Show(ItemPage page, string? seasonId)
        {
            currentSeason = seasons.FirstOrDefault(s => s.Id == seasonId);
            var number = currentSeason?.IndexNumber;
            var episodes = page.Items.Where(e => e is { IsEpisode: true, Id.Length: > 0 } &&
                    (e.SeriesId == null || e.SeriesId == series) &&
                    (seasonId == null || e.SeasonId == null || e.SeasonId == seasonId) &&
                    (!number.HasValue || !e.ParentIndexNumber.HasValue || e.ParentIndexNumber == number))
                .DistinctBy(e => e.Id).ToList();
            var playback = header.Playback;
            playback.RowSeasonId = seasonId;
            marks.Visibility = !client.Server.IsFnTv && currentSeason is { Type: "Season" } && currentSeason.Id != series &&
                !string.IsNullOrWhiteSpace(currentSeason.Id) && episodes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            bool complete = page.TotalRecordCount <= episodes.Count && page.Items.Count == episodes.Count &&
                (currentSeason?.ChildCount ?? 0) <= episodes.Count;
            HorizontalShelf? shelf = null;
            int index = -1;
            void ChooseTarget()
            {
                playback.ApplyEdits(episodes);
                bool waiting = currentSeason != null && IsMarking(client, WatchEdit.Season(series, currentSeason, true));
                if (currentSeason != null && marks.Visibility == Visibility.Visible)
                {
                    // A truncated list cannot establish the state of an entire season.
                    // A partially watched season must offer both commands directly.
                    bool all = complete && episodes.All(playback.Played);
                    bool none = complete && episodes.All(e => !playback.Played(e) && playback.Resume(e) <= 0);
                    SetCommandState(watched, all, waiting);
                    SetCommandState(unwatched, none, waiting);
                    AutomationProperties.SetItemStatus(marks, waiting ? "正在保存" :
                        all ? "全部已观看" : none ? "全部未观看" : complete ? "部分已观看" : "整季观看状态");
                }
                // Don't discard the selected edition or tracks during a pending
                // edit. NextUp predates a season reset and can point midway in.
                var pinned = waiting ? episodes.FirstOrDefault(e => e.Id == playback.TargetId) : null;
                var upcoming = playback.SeasonEdited ? null : next?.Id;
                MediaItem? recent = serverResume && next != null
                    ? episodes.FirstOrDefault(e => e.Id == next.Id) : null;
                if (localProgress != null)
                {
                    var byId = episodes.ToDictionary(e => e.Id);
                    recent = localProgress.Select(h => byId.GetValueOrDefault(h.ItemId)).FirstOrDefault(e => e != null);
                }
                MediaItem? start = item.IsEpisode ? item : pinned ?? recent ?? episodes.FirstOrDefault(e => playback.Resume(e) > 0) ??
                    episodes.FirstOrDefault(e => e.Id == upcoming && !playback.Played(e)) ??
                    episodes.FirstOrDefault(e => !playback.Played(e)) ?? episodes.FirstOrDefault();
                header.SetTarget(start, episodes);
                int selectedIndex = episodes.FindIndex(e => e.Id == start?.Id);
                if (shelf != null && index == selectedIndex) return;
                index = selectedIndex;
                info.Children.Clear();
                if (episodes.Count > 6 && index >= 0)
                    info.Children.Add(Btn($"定位第 {episodes[index].IndexNumber ?? index + 1} 集",
                        () => shelf?.Center(index), "InlineAction").Space(right: 8));
                if (episodes.Count > 0)
                    info.Children.Add(Txt($"共 {episodes.Count} 集", 13, "Muted").Space(right: 16));
            }
            playback.ChooseTarget = ChooseTarget;
            ChooseTarget();
            if (episodes.Count == 0)
            {
                owner.Episodes = null;
                row.Child = Txt("这一季暂无可播放的剧集。", 14, "Muted");
                return;
            }

            shelf = new HorizontalShelf(episodes.Count, i => EpisodeCard(client, episodes, i, playback, ct), 224, index);
            if (owner.Episodes == null && owner.RestoreEpisodes is { } prior && prior.Season == seasonId)
                shelf.RestoreLeadingIndex(prior.Index);
            owner.Episodes = (seasonId, shelf);
            AutomationProperties.SetName(shelf, "本季剧集");
            row.Child = shelf;
        }

        static Button SeasonCommand(bool played)
        {
            string label = played ? "整季标记为已观看" : "整季标记为未观看";
            var button = new Button
            {
                Content = played ? "整季已看" : "整季未看",
                ToolTip = label,
                Style = (Style)Application.Current.FindResource("Quiet"),
                FontSize = 13,
                Width = 72,
                Height = 28,
                MinHeight = 28,
                Padding = new(0)
            };
            AutomationProperties.SetName(button, label);
            return button;
        }

        static void SetCommandState(Button button, bool active, bool waiting)
        {
            button.IsEnabled = !active && !waiting;
            button.Opacity = waiting ? .56 : 1;
            button.Foreground = ColorOf(active ? "Text" : "Body");
            button.Background = active ? ColorOf("#23FFFFFF") : Brushes.Transparent;
        }

        async Task SetSeasonAsync(bool played)
        {
            var season = currentSeason;
            if (season == null || pending != null || Scroller.Content != owner || !owner.IsLoaded || ct.IsCancellationRequested ||
                !marks.IsVisible || !(played ? watched : unwatched).IsEnabled) return;
            ClaimVisiblePage();
            if (owner != Page) return;
            if (await MarkWatchedAsync(client, WatchEdit.Season(series, season, played)) &&
                owner == Page && currentSeason == season && pending == null)
                Toast(played ? "本季已标记为已观看" : "本季已标记为未观看");
        }

        void BusySeason(bool busy)
        {
            info.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
            loading.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            row.IsEnabled = !busy;
            marks.IsEnabled = !busy;
            header.SetBusy(busy);
            row.Opacity = busy ? .65 : 1;
        }

        void CancelSelection()
        {
            if (pending == null) return;
            var old = pending;
            pending = null;
            old.Cancel();
            BusySeason(false);
            picker!.SelectedIndex = committed;
        }

        async Task SelectAsync(int index)
        {
            if (owner.IsLoaded) ClaimVisiblePage();
            if (index == committed) { CancelSelection(); return; }
            if (!ReferenceEquals(owner, Page) || ct.IsCancellationRequested) return;
            string id = seasons[index].Id;
            if (!item.IsSeries)
            {
                Navigate(new(Section.Detail, item.Title, series, Season: id), true);
                return;
            }

            // Keep the hero, cast, picker focus and vertical scroll position intact. A cached page
            // can remain alive after leaving it, so cancellation alone does not prove ownership.
            var previous = pending;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
            pending = request;
            previous?.Cancel();
            BusySeason(true);
            try
            {
                var page = await client.EpisodesAsync(series, id, request.Token);
                if (pending != request || request.IsCancellationRequested || !ReferenceEquals(owner, Page)) return;
                Show(page, id);
                committed = index;
                _history.SetSeason(id);
            }
            catch (Exception) when (request.IsCancellationRequested || !ReferenceEquals(owner, Page)) { }
            finally
            {
                if (pending == request)
                {
                    pending = null;
                    BusySeason(false);
                    picker!.SelectedIndex = committed;
                }
            }
        }
    }

    internal Button EpisodeCard(EmbyClient client, IReadOnlyList<MediaItem> episodes, int index,
        DetailPlayback playback, CancellationToken ct)
    {
        var episode = episodes[index];
        bool active = episode.Id == playback.TargetId;
        string number = $"第 {episode.IndexNumber ?? index + 1} 集";
        string name = string.IsNullOrWhiteSpace(episode.Name) || episode.Name.Replace(" ", "") == number.Replace(" ", "")
            ? number : Format.Join(number, episode.Name);
        var frame = new Grid { Background = ColorOf("Surface") }.Rounded(Corners.Panel);
        frame.Children.Add(Icon(Glyph.Series, 24, "Muted"));
        var image = Poster.Cover();
        frame.Children.Add(image);
        if (Artwork.Server(client, episode, ArtworkType.Thumb, 580) is { } artwork)
            Poster.WhenNearViewport(image, artwork, _app.Art, ct);
        frame.Children.Add(new Border { Background = ColorOf("BottomFade") });
        var timing = new Grid { IsHitTestVisible = false };
        frame.Children.Add(timing);
        void Play() => playback.Start(episode, episodes);
        void Details()
        {
            if (Current.Kind == Section.Detail && Current.Id == episode.Id)
            {
                ClaimVisiblePage();
                Scroller.ScrollToTop();
                return;
            }
            Navigate(Route.Detail(episode));
        }
        // Opacity keeps the 44-DIP central play target available on the very
        // first touch. The rest of the thumbnail and the caption open details.
        var hover = new Grid { Background = ColorOf(Poster.HoverShade), Opacity = 0 };
        var quickPlay = Poster.QuickPlay(name, Play);
        hover.Children.Add(quickPlay);
        frame.Children.Add(hover);

        var title = Txt(name, 14, active ? "Text" : "Body", true);
        var body = Column(new RatioBox(16d / 9) { Child = frame }, title.Space(top: 8, bottom: 4));
        var card = LinkTo(body, name, Details);
        HorizontalShelf.RegisterCenterAction(card, quickPlay);
        (bool Active, bool Played, double Resume, double Duration)? rendered = null;
        void Highlight(bool highlighted)
        {
            hover.Opacity = highlighted ? 1 : 0;
            title.Foreground = ColorOf(highlighted || active ? "Text" : "Body");
        }
        void UpdateTiming()
        {
            active = episode.Id == playback.TargetId;
            bool played = playback.Played(episode);
            double resume = playback.Resume(episode);
            double seconds = playback.SecondsFor(episode);
            var state = (active, played, resume, seconds);
            if (rendered == state) return;
            rendered = state;
            timing.Children.Clear();
            if (played)
            {
                var done = Poster.WatchedMark();
                done.VerticalAlignment = VerticalAlignment.Top;
                AutomationProperties.SetName(done, "已观看");
                timing.Children.Add(done.Space(top: 8, right: 8));
            }
            else if (active)
            {
                var badge = Pill(resume > 0 ? "继续观看" : "待播放", GlassKind.Primary, "Ink");
                badge.VerticalAlignment = VerticalAlignment.Top;
                timing.Children.Add(badge.Space(8, 8));
            }
            if (seconds > 0)
            {
                var duration = Pill(Format.Time(seconds));
                duration.HorizontalAlignment = HorizontalAlignment.Right;
                duration.VerticalAlignment = VerticalAlignment.Bottom;
                timing.Children.Add(duration.Space(right: 8, bottom: 8));
                if (resume > 0) timing.Children.Add(Poster.ProgressBar(resume / seconds));
            }
            AutomationProperties.SetItemStatus(card, played ? "已观看" : "未观看");
            AutomationProperties.SetHelpText(card, Format.Join(Format.Duration(seconds), "按 Enter 播放，空格或 Shift + F10 查看详情"));
            Highlight(Poster.PreviewActive(card));
        }
        UpdateTiming();
        // Unmounted cards never keep a page or a replaced season alive. A cached
        // card must reconcile changes made in another page when it is restored.
        card.Loaded += (_, _) =>
        {
            playback.WatchChanged += UpdateTiming;
            playback.SelectionChanged += UpdateTiming;
            UpdateTiming();
        };
        card.Unloaded += (_, _) =>
        {
            playback.WatchChanged -= UpdateTiming;
            playback.SelectionChanged -= UpdateTiming;
        };
        Poster.TrackPreview(card, Highlight);
        card.PreviewTouchDown += (_, _) => Highlight(true);
        card.PreviewTouchUp += (_, _) => Highlight(Poster.PreviewActive(card));
        card.LostTouchCapture += (_, _) => Highlight(Poster.PreviewActive(card));
        card.MouseRightButtonUp += (_, e) => { e.Handled = true; Details(); };
        card.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
            {
                e.Handled = true;
                if (!e.IsRepeat) Play();
                return;
            }
            if (e.Key != Key.Apps && !(e.Key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift)) return;
            e.Handled = true;
            if (!e.IsRepeat) Details();
        };
        return card;
    }
}
