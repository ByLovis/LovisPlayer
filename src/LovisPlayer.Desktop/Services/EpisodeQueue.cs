namespace LovisPlayer.Desktop.Services;

/// <summary>Fetch only the season needed for playback. Never follow recommendations into a different series.</summary>
internal static class EpisodeQueue
{
    public static async Task<(List<PlayItem> Items, int Index)?> SeasonAsync(EmbyClient client, PlayItem selected, CancellationToken ct)
    {
        if (selected.Media is not { IsEpisode: true, SeriesId: { Length: > 0 } series } episode) return null;
        var page = await client.EpisodesAsync(series, episode.SeasonId, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var season = Matches(page, client.Server, series, episode.SeasonId, episode.ParentIndexNumber);
        int index = season.FindIndex(x => x.Path == selected.Path);
        if (index < 0) return null;
        season[index] = selected;
        return (season, index);
    }

    public static async Task<List<PlayItem>> NextAsync(EmbyClient client, MediaItem tail, CancellationToken ct)
    {
        if (!tail.IsEpisode || tail.SeriesId is not { Length: > 0 } series || tail.ParentIndexNumber is not > 0) return [];
        var seasons = await client.SeasonsAsync(series, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var next = seasons.Items.Where(s => s is { Type: "Season", Id.Length: > 0 } &&
                s.IndexNumber > tail.ParentIndexNumber && s.Id != tail.SeasonId && (s.SeriesId == null || s.SeriesId == series))
            .MinBy(s => s.IndexNumber);
        if (next == null) return [];
        var page = await client.EpisodesAsync(series, next.Id, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return Matches(page, client.Server, series, next.Id, next.IndexNumber);
    }

    private static List<PlayItem> Matches(ItemPage page, LibrarySource source, string series, string? season, int? number) =>
        page.Items.Where(e => e is { IsEpisode: true, Id.Length: > 0 } && e.SeriesId == series &&
                (season == null || e.SeasonId == null || e.SeasonId == season) &&
                (!number.HasValue || !e.ParentIndexNumber.HasValue || e.ParentIndexNumber == number))
            .DistinctBy(e => e.Id).Select(e => PlayItem.FromEmby(source, e)).ToList();
}
