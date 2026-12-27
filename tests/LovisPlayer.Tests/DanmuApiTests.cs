using System.Net;
using System.Text;
using System.Text.Json;
using LovisPlayer.Core;

namespace LovisPlayer.Tests;

internal static partial class DanmuApiTests
{
    private const string Root = "https://danmu.invalid/reverse/fixture-key";
    private const string Api = Root + "/api/v2/";
    private const string Title = "系列 & 作品";
    private const string Match = "系列 & 作品 S02E03";

    internal static async Task RunAsync()
    {
        await QueryPrivacyAsync();
        await MatchSearchAndLoadAsync();
        await SeasonMatchingAsync();
        await RejectionsAndCancellationAsync();
        await MultipleServicesAsync();
    }

    private static void Ensure(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("danmu_api: " + message);
    }

    private static async Task<T> RejectAsync<T>(Func<Task> start) where T : Exception
    {
        try { await start(); }
        catch (T e) { return e; }
        throw new InvalidOperationException("danmu_api: expected " + typeof(T).Name);
    }

    private static async Task QueryPrivacyAsync()
    {
        var episode = new MediaItem
        {
            Type = "Episode",
            Name = "Episode title must not appear",
            SeriesName = Title,
            ParentIndexNumber = 2,
            IndexNumber = 3,
            Id = "id-must-not-appear",
            SeriesId = "series-id-must-not-appear"
        };
        Ensure(DanmuQuery.FromMedia(episode) == new DanmuQuery(Title, Match) { Season = 2, Episode = 3 }, "episode match");
        var unknown = new MediaItem { Type = "Episode", SeriesName = Title, IndexNumber = 3 };
        Ensure(DanmuQuery.FromMedia(unknown) == null && DanmuQuery.SearchTitle(unknown) == Title,
            "missing season should only offer the series title for manual search");
        Ensure(DanmuQuery.FromMedia(new MediaItem
        {
            Type = "Episode",
            SeriesName = Title,
            IndexNumber = 1,
            ParentIndexNumber = -1
        }) == null, "negative season must not match");
        Ensure(DanmuQuery.SearchTitle(new MediaItem { Type = "Episode", SeriesName = "https://private.invalid/path" }) == null,
            "manual fallback should never expose a media URL");
        Ensure(DanmuQuery.FromMedia(new MediaItem { Name = "电影", Type = "Movie", ProductionYear = 2025 }) ==
            new DanmuQuery("电影", "电影 (2025)"), "movie title and year");
        Ensure(DanmuQuery.FromMedia(new MediaItem { Type = "Episode", Name = "剧集", IndexNumber = 1 }) == null,
            "do not search for an episode without a series title");
        Ensure(DanmuQuery.FromMedia(new MediaItem
        {
            Type = "Episode",
            SeriesName = "剧集",
            IndexNumber = 2,
            ParentIndexNumber = 0
        })?.MatchName == "剧集 S00E02", "Emby specials are not season one");
        Ensure(DanmuQuery.FromFileTitle("测试 S01E02.mkv")?.MatchName == "测试 S01E02", "strip file suffix");
        Ensure(!new DanmakuOptions().AllowFileNames, "file names require explicit permission");
        foreach (string suffix in new[] { "", "/", "/api/v2", "/api/v2/" })
            Ensure(DanmuApi.ServiceRoot(Root + suffix).AbsoluteUri == Api, "prefix and token normalization");
        foreach (string value in new[] { "", "file:///C:/movie.xml", @"\\host\movie.json", "https://a:b@dm.invalid",
                     "https://dm.invalid/token?hidden", "https://dm.invalid/path#hidden", "http://dm.invalid/{name}" })
            await RejectAsync<ArgumentException>(() => Task.FromResult(DanmuApi.ServiceRoot(value)));

        using var http = new HttpClient(new Mock((_, _) => throw new InvalidOperationException("No requests expected.")));
        var api = new DanmuApi(http, Root);
        foreach (string name in new[] { "stream.mp4?token=hidden", "title API_KEY: hidden", "poster?sig=secret",
                     @"C:\私有目录\媒体", "../folder/video", "file:///D:/video", "https://media.invalid/stream",
                     "https%3A%2F%2Fmedia.invalid%2Fsecret", "title%253Ftoken%253Dhidden", "Bearer guest",
                     new string('a', 40), "a\tb", "network/filename.mp4", "X-Emby-Token abc", "token_private",
                     "token-guest", "movie%20API-key%20private" })
        {
            Ensure(DanmuQuery.FromFileTitle(name) == null && DanmuQuery.FromMedia(new() { Name = name }) == null,
                "sensitive metadata");
            await RejectAsync<ArgumentException>(() => api.MatchAsync(name));
            await RejectAsync<ArgumentException>(() => api.SearchAsync(name));
        }
        await RejectAsync<ArgumentException>(() => DanmakuLoader.DownloadAsync(http, new Uri("file:///C:/movie.xml")));
    }

    private static async Task MatchSearchAndLoadAsync()
    {
        int sent = 0;
        using var http = new HttpClient(new Mock(async (request, ct) =>
        {
            var uri = request.RequestUri!;
            Ensure(request.Headers.Authorization == null && !request.Headers.Contains("Cookie") &&
                !request.Headers.Contains("X-Emby-Token"), "no inherited authentication");
            Ensure(uri.AbsoluteUri.StartsWith(Api, StringComparison.Ordinal), "never follow links in results");
            if (sent++ == 0)
            {
                Ensure(request.Method == HttpMethod.Post && uri.AbsoluteUri == Api + "match", "match endpoint");
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var json = body.RootElement;
                Ensure(json.EnumerateObject().Count() == 2 && json.GetProperty("fileName").GetString() == Match &&
                    json.GetProperty("matchMode").GetString() == "fileNameOnly", "only minimal metadata");
                return Json("""
                    {"success":true,"isMatched":true,"matches":[{"episodeId":"303","animeTitle":"系列 & 作品","seasonNumber":2,
                    "episodeTitle":"第三集","url":"https://foreign.invalid/must-not-fetch"}]}
                    """);
            }
            Ensure(request.Method == HttpMethod.Get, "search and comments use GET");
            if (uri.AbsoluteUri == Api + "search/anime?keyword=" + Uri.EscapeDataString(Title))
                return Json("""
                    {"success":true,"animes":[{"animeId":-1},{"animeId":"123","animeTitle":"系列 & 作品",
                    "typeDescription":"TV","episodeCount":"28","imageUrl":"https://foreign.invalid/cover"}]}
                    """);
            if (uri.AbsoluteUri == Api + "bangumi/123")
                return Json("""
                    {"success":true,"bangumi":{"episodes":[{"episodeId":"../escape"},
                        {"episodeId":303,"episodeTitle":"第三集","episodeNumber":"3"}]}}
                    """);
            Ensure(uri.AbsoluteUri == Api + "comment/303?format=json", "comments endpoint");
            return Json("""
                {"success":true,"comments":[{"cid":55,"p":"2.5,1,16777215,user","m":"后发","t":2.5,"like":4},
                    {"cid":2,"p":"0,5,255,user","m":"先发","like":0}]}
                """);
        }));
        var api = new DanmuApi(http, Root);
        var match = await api.MatchAsync(Match);
        Ensure(match is { Id: 303, Title: Title, EpisodeTitle: "第三集" }, "unique match");
        var comments = await api.CommentsAsync(match!);
        Ensure(comments.Count == 2 && comments[0] == new DanmakuComment(0, "先发", 255, DanmakuMode.Top) &&
            comments[1] == new DanmakuComment(2.5, "后发"), "timing and modes");
        var program = (await api.SearchAsync(Title)).Single();
        Ensure(program == new DanmuProgram(123, Title, "TV", 28), "search");
        var episode = (await api.EpisodesAsync(program)).Single();
        Ensure(episode is { Id: 303, Number: 3, Title: Title }, "episode selection");
        Ensure((await api.CommentsAsync(episode)).SequenceEqual(comments) && sent == 5, "manual load");
    }

    private static async Task RejectionsAndCancellationAsync()
    {
        foreach (Exception error in new Exception[] { new HttpRequestException(Root), new TimeoutException(Root),
                     new JsonException(Root), new ArgumentException(Root), new InvalidDataException(Root),
                     new ServiceException(Root, HttpStatusCode.Redirect), new ServiceException(Root, HttpStatusCode.Forbidden),
                     new ServiceException(Root, HttpStatusCode.BadGateway), new IOException(Root) })
            Ensure(!DanmuApi.DescribeError(error).Contains("fixture-key"), "URI or token in a network error");
        var episode = new DanmuEpisode(1, "作品", "第一集", 1);
        foreach (string reply in new[] { """{"isMatched":false,"matches":[{"episodeId":1}]}""",
                     """{"matches":[]}""", """{"matches":[{"episodeId":1},{"episodeId":2}]}""",
                     """{"matches":[{"episodeId":"https://other.invalid"}]}""" })
        {
            using var http = new HttpClient(new Mock((_, _) => Task.FromResult(Json(reply))));
            Ensure(await new DanmuApi(http, Root).MatchAsync(Title) == null, "untrusted or ambiguous response");
        }

        using var failed = new HttpClient(new Mock((_, _) =>
            Task.FromResult(Json("""{"success":false,"errorMessage":"must-never-echo","comments":[]}"""))));
        var api = new DanmuApi(failed, Root);
        var problem = await RejectAsync<InvalidDataException>(() => api.MatchAsync(Title));
        Ensure(!problem.Message.Contains("must-never-echo"), "server failures do not leak details");
        await RejectAsync<InvalidDataException>(() => api.CommentsAsync(episode));
        using var denied = new HttpClient(new Mock((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized))));
        Ensure((await RejectAsync<ServiceException>(() => new DanmuApi(denied, Root).SearchAsync(Title))).Unauthorized,
            "authentication failures");
        using var oversized = new HttpClient(new Mock((_, _) =>
        {
            var response = Json("{}");
            response.Content.Headers.ContentLength = DanmakuParser.MaxBytes + 1L;
            return Task.FromResult(response);
        }));
        await RejectAsync<InvalidDataException>(() => new DanmuApi(oversized, Root).CommentsAsync(episode));

        using var stop = new CancellationTokenSource();
        using var delayed = new HttpClient(new Mock(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Json("{}");
        }));
        var task = new DanmuApi(delayed, Root).SearchAsync(Title, stop.Token);
        stop.Cancel();
        await RejectAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(value, Encoding.UTF8, "application/json")
    };

    private sealed class Mock(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => response(request, ct);
    }
}
