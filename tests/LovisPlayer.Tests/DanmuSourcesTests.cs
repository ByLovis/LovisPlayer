using System.Net;
using System.Text.Json;
using LovisPlayer.Core;

namespace LovisPlayer.Tests;

internal static partial class DanmuApiTests
{
    private static async Task SourceEditionsAsync()
    {
        string[] roots = [Root, "https://second.invalid/fixture"];
        var film = DanmuQuery.FromMedia(new MediaItem { Name = "沙丘", ProductionYear = 2021 })!;
        int downloads = 0;
        using var remakes = new HttpClient(new Mock((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/match"))
                return Task.FromResult(Json("""{"matches":[{"animeTitle":"沙丘 (1984)","episodeId":42}]}"""));
            Interlocked.Increment(ref downloads);
            return Task.FromResult(Json("""{"comments":[{"m":"错误年份","p":"1,1,1,u"}]}"""));
        }));
        Ensure(await new DanmuApi(remakes, Root).MatchAsync(film) == null &&
            (await new DanmuSources(remakes, roots).MatchAsync(film)).Episode == null && downloads == 0,
            "an explicit movie-year conflict fetched a comment timeline");

        foreach (string alternative in new[] { "老友记 第九季 (2001)", "老友记 第八季 (2002)", "另一部剧 第八季 (2001)", "S09E05" })
        {
            using var http = new HttpClient(new Mock((request, _) =>
            {
                var uri = request.RequestUri!;
                if (uri.AbsolutePath.Contains("/search/"))
                    return Task.FromResult(Json("""{"animes":[{"animeTitle":"老友记","animeId":77}]}"""));
                bool second = uri.Host == "second.invalid";
                bool conflict = alternative == "S09E05";
                return Task.FromResult(Json(JsonSerializer.Serialize(new
                {
                    bangumi = new
                    {
                        animeTitle = second && !conflict ? alternative : "老友记 第八季 (2001)",
                        episodes = new[] { new
                        {
                            episodeTitle = second && conflict ? alternative : "第5集",
                            seasonNumber = conflict ? (int?)8 : null, episodeId = 5
                        } }
                    }
                })));
            }));
            var sources = new DanmuSources(http, roots);
            var program = (await sources.SearchAsync("老友记")).Items.Single();
            var results = await sources.EpisodesAsync(program);
            Ensure(results.Items.Count == 2, "different detail seasons, years, shows or conflicting episode titles merged");
        }
    }

    private static async Task SourceFailuresAsync()
    {
        using var http = new HttpClient(new Mock((request, _) => Task.FromResult(Json(request.RequestUri!.Host switch
        {
            "broken.invalid" => """{"animes":[{"animeId":5,"animeTitle":"\uD800"}]}""",
            "garbled.invalid" => """{"animes":[{"animeId":"\uD800","animeTitle":"系列"}]}""",
            "numbers.invalid" => """{"animes":[{"animeId":7,"animeTitle":"剧名 (20٢١)"}]}""",
            _ => """{"animes":[{"animeId":2,"animeTitle":"正常"}]}"""
        }))));
        var result = await new DanmuSources(http, [Root, "https://broken.invalid", "https://garbled.invalid",
            "https://numbers.invalid"]).SearchAsync("剧名");
        Ensure(result.Failed == 2 && result.Items.Count == 2 && result.Items[0].Item.Title == "正常",
            "invalid surrogate or year on one service damaged another");
    }

    private static async Task MultipleServicesAsync()
    {
        const string other = "https://other.invalid/another-token";
        const string denied = "https://denied.invalid/denied-token";
        var roots = DanmuApi.NormalizeAddresses([" ", $" {Root} ", Api, Root + "/", other, denied]);
        Ensure(roots.SequenceEqual([Root, other, denied]), "repeated service addresses");
        Ensure(DanmuApi.NormalizeAddresses([Root, Root.ToUpperInvariant()]).Length == 2, "case-sensitive path tokens");
        await RejectAsync<ArgumentException>(() => Task.FromResult(DanmuApi.NormalizeAddresses(
            Enumerable.Range(0, DanmuApi.MaxSources + 1).Select(i => Root + "/" + i))));
        int firstHits = 0, secondHits = 0, deniedHits = 0;
        var together = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new Mock(async (request, token) =>
        {
            var uri = request.RequestUri!;
            bool first = uri.Host == "danmu.invalid";
            bool fail = uri.Host == "denied.invalid";
            var ownRoot = first ? Root : fail ? denied : other;
            Ensure(uri.AbsoluteUri.StartsWith(ownRoot + "/api/v2/", StringComparison.Ordinal),
                "token or lookup leaked across services");
            if (fail)
            {
                Interlocked.Increment(ref deniedHits);
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }
            if (first) Interlocked.Increment(ref firstHits);
            else Interlocked.Increment(ref secondHits);
            var path = uri.AbsoluteUri[(ownRoot.Length + "/api/v2/".Length)..];
            if (path == "match")
            {
                if (first) await together.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
                else together.TrySetResult();
                return Json(JsonSerializer.Serialize(new
                {
                    matches = new[] { new
                {
                    animeTitle = "老友记 第八季 (2001)", episodeId = first ? 71 : 92, episodeTitle = "第5集"
                } }
                }));
            }
            if (path == "search/anime?keyword=" + Uri.EscapeDataString("老友记"))
                return Json(JsonSerializer.Serialize(new
                {
                    animes = new[]
                {
                    new { animeId = first ? 11 : 22, animeTitle = first ? "老友记 第八季 (2001)" : "老友记 S08 (2001)" },
                    new { animeId = 55, animeTitle = first ? "老友记 第八季 (2012)" : "老友记 第九季 (2002)" }
                }
                }));
            if (path == (first ? "bangumi/11" : "bangumi/22"))
                return Json(JsonSerializer.Serialize(new
                {
                    bangumi = new
                    {
                        episodes = new[] { new
                {
                    episodeId = first ? 71 : 92, episodeTitle = first ? "第5集" : "Episode 05"
                } }
                    }
                }));
            Ensure(path == (first ? "comment/71?format=json" : "comment/92?format=json"), "wrong per-source episode ID");
            return Json(first
                ? """{"comments":[{"m":"相同","p":"1,1,255,u"},{"m":"首条","p":"0,1,1,u"},{"m":"相同","p":"1.05,1,1,u"}]}"""
                : """{"comments":[{"m":"相同","p":"1.1,1,1,u"},{"m":"末条","p":"2,1,1,u"},{"m":"相同","p":"1.55,1,1,u"}]}""");
        }));

        var api = new DanmuSources(http, [.. roots, Api]);
        var query = DanmuQuery.FromFileTitle("老友记S08E05.mkv")!;
        var track = await api.MatchAsync(query);
        Ensure(api.Count == 3 && firstHits == 2 && secondHits == 2 && deniedHits == 1, "source count or duplicate requests");
        Ensure(track is { Sources: 2, Failed: 1, Limited: false, Episode.Id: 71 } && !track.Label.Contains("token") &&
            track.Comments.Select(c => c.Seconds).SequenceEqual([0, 1, 1.05, 1.55, 2]), "stable, cross-source-only deduplication");

        var programs = await api.SearchAsync(query.Title);
        Ensure(programs.Failed == 1 && programs.Items.Count == 3 && programs.Items[0].Origin == "2 个来源" &&
            programs.Items[1].Item.Id == programs.Items[2].Item.Id, "same ID in two catalogs or different seasons merged");
        var episodes = await api.EpisodesAsync(programs.Items[0]);
        var choice = episodes.Items.Single();
        Ensure(choice.Origin == "2 个来源" && query.Matches(choice.Item), "manual season and episode grouping");
        var manual = await api.CommentsAsync(choice);
        Ensure(manual.Sources == 2 && manual.Comments.SequenceEqual(track.Comments), "manual aggregate differs from automatic");
        int previous = firstHits;
        var selected = await api.SearchAsync(query.Title, source: 1);
        var one = await api.CommentsAsync((await api.EpisodesAsync(selected.Items[0])).Items.Single());
        Ensure(one.Sources == 1 && one.Comments.Count == 3 && firstHits == previous && deniedHits == 2,
            "selecting one service contacted a different source");
        await RejectAsync<ArgumentException>(() => api.SearchAsync("https://example.invalid/secret"));
        await RejectAsync<ArgumentOutOfRangeException>(() => api.SearchAsync(query.Title, source: 3));
        Ensure(firstHits == previous, "unsafe keyword reached a service");

        using var allFailed = new HttpClient(new Mock((_, _) => throw new HttpRequestException(Root)));
        var error = await RejectAsync<HttpRequestException>(() => new DanmuSources(allFailed, roots).SearchAsync(query.Title));
        Ensure(!DanmuApi.DescribeError(error).Contains("fixture-key"), "aggregated failure leaked a token");

        using var cancel = new CancellationTokenSource();
        int started = 0, stopped = 0;
        using var pending = new HttpClient(new Mock(async (_, token) =>
        {
            Interlocked.Increment(ref started);
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { Interlocked.Increment(ref stopped); }
            return Json("{}");
        }));
        var many = new DanmuSources(pending, Enumerable.Range(0, DanmuApi.MaxSources).Select(i => Root + "/" + i));
        var task = many.SearchAsync(query.Title, cancel.Token);
        cancel.Cancel();
        await RejectAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(3)));
        Ensure(started == 4 && started == stopped, "in-flight or queued source outlived cancellation");
        await SourceEditionsAsync();
        await SourceFailuresAsync();
        Console.WriteLine("PASS  Multi-source danmu_api search, dispatch, aggregation, partial failure, isolation and cancellation.");
    }
}
