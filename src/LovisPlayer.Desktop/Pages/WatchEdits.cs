namespace LovisPlayer.Desktop;

// The season endpoint can omit SeriesId, and episode summaries can omit SeasonId.
// Prefer the actual season ID and use the number only within the same series.
internal readonly record struct WatchEdit(string Id, string? SeriesId, string? SeasonId, int? Number,
    bool WholeSeason, bool Played)
{
    public static WatchEdit Episode(MediaItem item, bool played, string? season = null) =>
        new(item.Id, item.SeriesId, item.SeasonId ?? season, item.ParentIndexNumber, false, played);

    public static WatchEdit Season(string series, MediaItem item, bool played) =>
        new(item.Id, series, item.Id, item.IndexNumber, true, played);

    public bool Affects(MediaItem episode, string? season)
    {
        if (!WholeSeason) return Id == episode.Id;
        if (!episode.IsEpisode || episode.SeriesId != null && episode.SeriesId != SeriesId) return false;
        if ((episode.SeasonId ?? season) is { Length: > 0 } id) return id == Id;
        return Number.HasValue && episode.SeriesId == SeriesId && episode.ParentIndexNumber == Number;
    }

    public bool AffectsTile(MediaItem item) =>
        item.Id == SeriesId || item.Id == SeasonId || Affects(item, null);

    public bool Overlaps(WatchEdit other)
    {
        if (Id == other.Id) return true;
        if (WholeSeason == other.WholeSeason) return false;
        if (SeasonId != null && other.SeasonId != null) return SeasonId == other.SeasonId;
        // A header can arrive before its season. Don't start a conflicting write
        // until we can distinguish the two items or the first write completes.
        return SeriesId != null && SeriesId == other.SeriesId &&
            (!Number.HasValue || !other.Number.HasValue || Number == other.Number);
    }
}

public partial class MainWindow
{
    // Selecting a saved source again creates a new client. A write already sent
    // to Emby still belongs to the same account, even after a token refresh.
    private readonly record struct WatchAccount(string Key, string Address, string Server, string User)
    {
        public static WatchAccount For(LibrarySource source) =>
            new(source.Key, source.Address, source.ServerId, source.UserId);
    }

    private readonly Dictionary<(WatchAccount Account, string Id), WatchEdit> _pendingMarks = [];

    private bool? PendingMark(EmbyClient client, MediaItem episode, string? season)
    {
        var account = WatchAccount.For(client.Server);
        foreach (var (key, edit) in _pendingMarks)
            if (key.Account == account && edit.Affects(episode, season)) return edit.Played;
        return null;
    }

    private bool IsMarking(EmbyClient client, WatchEdit change)
    {
        var account = WatchAccount.For(client.Server);
        return _pendingMarks.Any(entry => entry.Key.Account == account && entry.Value.Overlaps(change));
    }

    private void ObserveWatchList(Func<WatchEdit, bool> affected)
    {
        var page = Page;
        page.EpisodeWatchChanged = (edit, saved) =>
        {
            if (!saved || !affected(edit)) return;
            page.ProgressOutdated = true;
            // An edit may finish after Back already restored the list. A list
            // still loading will check this flag when its first render completes.
            if (page == Page && Busy.Visibility != Visibility.Visible) ScheduleProgressRefresh();
        };
    }

    private async Task<bool> MarkWatchedAsync(EmbyClient client, WatchEdit edit)
    {
        if (_closed || !ReferenceEquals(client, Emby) || IsMarking(client, edit)) return false;
        var account = WatchAccount.For(client.Server);
        var key = (account, edit.Id);
        _pendingMarks.Add(key, edit);
        bool saved = false;
        void Publish(PageContent page) => page.EpisodeWatchChanged?.Invoke(edit, saved);
        void PublishToLibrary()
        {
            if (_closed || Emby is not { } active || WatchAccount.For(active.Server) != account) return;
            Publish(Page);
            if (Scroller.Content is PageContent visible && visible != Page) Publish(visible);
            foreach (var entry in _recent)
                if (ReferenceEquals(entry.Key.Client, active)) Publish(entry.Content);
        }
        try
        {
            // Pending values only affect presentation. Removing one on failure
            // reveals every episode's own previous flag and resume position.
            PublishToLibrary();
            if (_app.PendingStop(client) is { } stop) await stop;
            if (_closed || !ReferenceEquals(client, Emby)) return false;
            // One write to the season ID covers children not present in this
            // response. Never fall back to a partially successful per-item loop.
            await client.SetPlayedAsync(edit.Id, edit.Played);
            saved = true;
            return !_closed && ReferenceEquals(client, Emby);
        }
        catch (Exception) when (_closed || !ReferenceEquals(client, Emby)) { return false; }
        finally
        {
            _pendingMarks.Remove(key);
            PublishToLibrary();
        }
    }
}
