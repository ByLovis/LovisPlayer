using LovisPlayer.Core;

namespace LovisPlayer.Tests;

// Opt-in protocol probe. There are no default hosts and no response bodies, addresses or IDs in test output.
internal static class DanmuLiveTests
{
    internal static async Task VerifySeasonAsync()
    {
        Console.WriteLine("Enter danmu_api base address. Input is hidden.");
        using var http = Endpoints.Client(TimeSpan.FromSeconds(65));
        var api = new DanmuApi(http, LiveTests.ReadSecret());
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct = timeout.Token;
        var media = DanmuQuery.FromMedia(new MediaItem
        {
            Type = "Episode",
            SeriesName = "老友记",
            ParentIndexNumber = 8,
            IndexNumber = 5
        })!;
        var file = DanmuQuery.FromFileTitle("老友记S08E05.mkv");
        var local = DanmuQuery.FromFileTitle("老友记第八季第5集");
        if (file != media || local != media) throw new InvalidDataException();
        var episode = await api.MatchAsync(media, ct);
        if (episode == null || episode.DisplayNumber != 5 || !media.Matches(episode))
            throw new InvalidDataException();
        Console.WriteLine("PASS  Normalized Emby, S08E05 and Chinese titles. The service matched season 8 episode 5.");
        var comments = await api.CommentsAsync(episode, ct);
        if (comments.Count == 0 || comments.Zip(comments.Skip(1)).Any(pair => pair.Second.Seconds < pair.First.Seconds))
            throw new InvalidDataException();
        Console.WriteLine($"  Timed, ordered comments: {comments.Count}.");
        var programs = await api.SearchAsync(media.Title, ct);
        var candidates = programs.Where(media.Matches).ToList();
        Console.WriteLine($"  Matching season: {candidates.Count}/{programs.Count}.");
        var episodes = await api.EpisodesAsync(candidates.First(), ct);
        var selected = episodes.Single(media.Matches);
        if (selected.DisplayNumber != 5) throw new InvalidDataException();
        Console.WriteLine($"PASS  Correct season and a unique fifth episode among {episodes.Count} listed episodes.");
    }

    internal static async Task RunAsync()
    {
        Console.WriteLine("Enter danmu_api base address. Input is hidden.");
        using var http = Endpoints.Client(TimeSpan.FromSeconds(45));
        var api = new DanmuApi(http, LiveTests.ReadSecret());
        var query = DanmuQuery.FromMedia(new MediaItem
        {
            Type = "Episode",
            SeriesName = "葬送的芙莉莲",
            ParentIndexNumber = 1,
            IndexNumber = 1
        })!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = timeout.Token;
        var match = await api.MatchAsync(query.MatchName, ct);
        Console.WriteLine($"Auto match: {match != null}");
        var programs = await api.SearchAsync(query.Title, ct);
        Console.WriteLine($"Search results: {programs.Count}");
        var episodes = await api.EpisodesAsync(programs.First(), ct);
        Console.WriteLine($"Episodes: {episodes.Count}");
        var comments = await api.CommentsAsync(match ?? episodes.First(), ct);
        Console.WriteLine($"Timed comments: {comments.Count}");
        if (match == null || episodes.Count == 0 || comments.Count == 0 ||
            comments.Zip(comments.Skip(1)).Any(pair => pair.Second.Seconds < pair.First.Seconds))
            throw new InvalidDataException();
        Console.WriteLine("PASS  danmu_api automatic match, search, episodes and timed comments.");
    }
}
