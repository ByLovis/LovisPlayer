using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LovisPlayer.Core;

namespace LovisPlayer.Tests;

internal static class FnTvTests
{
    private static void Check(bool ok)
    {
        if (!ok) throw new InvalidOperationException("Unexpected FnTV protocol result.");
    }

    internal static async Task RunAsync()
    {
        using var handler = new Server();
        using var http = new HttpClient(handler);
        foreach (var invalid in new[] { "8.8.8.8", "https://example.org", "http://user@192.168.1.2", "172.32.0.1" })
        {
            try
            {
                await FnTvClient.LoginAsync(http, invalid, "test", "test", "device");
                throw new InvalidOperationException("Accepted invalid LAN address.");
            }
            catch (ArgumentException) { }
        }
        static LibrarySource Reload(LibrarySource account) =>
            JsonSerializer.Deserialize<LibrarySource>(JsonSerializer.Serialize(account))!;
        foreach (var address in new[] { "http://192.168.1.2:80", "http://192.168.1.2:5666", "https://192.168.1.2:8443" })
        {
            var origin = new Uri(address).GetLeftPart(UriPartial.Authority);
            using var connection = new HttpClient(new Server(origin));
            var account = await FnTvClient.LoginAsync(connection, address, "test", "pw", "device");
            var saved = Reload(account);
            Check(new Uri(saved.Address).GetLeftPart(UriPartial.Authority) == origin);
            var restored = new EmbyClient(connection, saved, "device", true);
            var playback = await restored.PrepareAsync(await restored.ItemAsync("ep"));
            Check(playback.Media.Address.GetLeftPart(UriPartial.Authority) == origin);
        }
        var source = await FnTvClient.LoginAsync(http, "192.168.1.2", "test", "pw", "device");
        Check(source.IsFnTv && source.Secret == "session" && source.Address == "http://192.168.1.2:8005/");
        var client = new EmbyClient(http, Reload(source), "device", true);
        Check((await client.ViewsAsync()).Single().Id == "lib");
        Check((await client.ItemsAsync(new(Parent: "lib"))).Items.Single().IsSeries);
        await client.ItemsAsync(new(Parent: "lib", Types: "Movie,Series,Video,BoxSet", Start: 48));
        await client.ItemsAsync(new(Parent: "movies", Types: "Movie,BoxSet"));
        await client.ItemsAsync(new(Parent: "series", Types: "Series"));
        var day = DateOnly.FromDayNumber(5);
        var sample = await client.RecommendationsAsync(day, false, default);
        Check(sample.Items.Single().Id == "page-3" && handler.RecommendationPages.SequenceEqual([1, 3]));
        client.Server.Recommendations = new(day, false, ["page-3"], sample.TotalRecordCount);
        var reopened = new EmbyClient(http, Reload(client.Server), "device", true);
        Check((await reopened.RecommendationsAsync(day, false, default)).Items.Single().Id == "page-3");
        Check(handler.RecommendationPages.SequenceEqual([1, 3, 3]));
        await reopened.RecommendationsAsync(day.AddDays(1), true, default);
        Check(handler.RecommendationPages.SequenceEqual([1, 3, 3, 1]));
        Check((await client.ItemsAsync(new(Search: "absent"))).TotalRecordCount == 0);
        Check((await client.ItemsAsync(new(Search: "SHOW"))).TotalRecordCount == 1);
        Check((await client.ItemsAsync(new(Filter: "IsUnplayed"))).TotalRecordCount == 1);
        Check((await client.ItemsAsync(new(Filter: "IsPlayed"))).TotalRecordCount == 0);
        Check((await client.ItemsAsync(new(Filter: "IsFavorite"))).TotalRecordCount == 1);
        Check((await client.EpisodesAsync("show", null)).Items.Single().SeriesId == "show");
        Check((await client.ResumeAsync()).Items.Single().Resume == 51);
        HistoryEntry[]? local =
        [
            new() { SourceId = "other", ItemId = "ep", Seconds = 42, Duration = 120 },
            new() { SourceId = source.Key, ItemId = "ep", Seconds = 102.17, Duration = 120, EmbyType = "Episode" },
            new() { SourceId = source.Key, ItemId = "finished", Seconds = 119, Duration = 120 },
            new() { SourceId = source.Key, ItemId = "reset", Seconds = 0, Duration = 120 }
        ];
        var offline = new EmbyClient(http, source, "device", localFnTvHistory: () => local);
        Check((await offline.ResumeAsync()).Items.Single().Resume == 102.17);
        Check((await offline.ItemsAsync(new(Filter: "IsResumable"))).TotalRecordCount == 1);
        Check((await offline.ItemAsync("ep")).Resume == 102.17);
        Check((await offline.EpisodesAsync("show", "season")).Items.Single().Resume == 102.17);
        local =
        [
            new() { SourceId = source.Key, ItemId = "new", Title = "Show   S02E05  Five", EmbyType = "Episode", Seconds = 20 },
            new() { SourceId = source.Key, ItemId = "old", Title = "Show   S02E06  Six", EmbyType = "Episode", Seconds = 45 }
        ];
        Check((await offline.ResumeAsync()).Items.Single().Id == "new");
        local =
        [
            new() { SourceId = source.Key, ItemId = "ep", Title = "Show   S03E01  One", SeriesId = "a", EmbyType = "Episode", Seconds = 12 },
            .. local,
            new() { SourceId = source.Key, ItemId = "alt", Title = "Show   S01E01  One", SeriesId = "b", EmbyType = "Episode", Seconds = 13 },
            new() { SourceId = source.Key, ItemId = "movie", Title = "Show", EmbyType = "Movie", Seconds = 14 }
        ];
        var shelf = await offline.ItemsAsync(new(Filter: "IsResumable", Limit: 2));
        Check(shelf.TotalRecordCount == 3 && shelf.Items.Select(i => i.Id).SequenceEqual(["ep", "alt"]));
        local = [];
        Check((await offline.ResumeAsync()).Items.Count == 0 && (await offline.ItemAsync("ep")).Resume == 0);
        local = null;
        Check((await offline.ResumeAsync()).Items.Single().Resume == 51 && (await offline.ItemAsync("ep")).Resume == 51);
        var item = await client.ItemAsync("ep");
        Check(item.Resume == 51 && item.SeasonId == "season");
        var ticket = await client.PrepareAsync(item);
        Check(ticket.Media.Address.AbsoluteUri == "http://192.168.1.2:8005/v/api/v1/media/range/file" &&
            ticket.Media.Headers["Authorization"] == "session");
        try
        {
            client.SubtitleStream(ticket, 2);
            throw new InvalidOperationException("An FnTV ticket produced an Emby subtitle request.");
        }
        catch (InvalidDataException) { }
        await using (var relay = new MediaRelay(http))
        {
            using var viewer = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(6) };
            using var request = new HttpRequestMessage(HttpMethod.Get, relay.Register(ticket.Media));
            request.Headers.Range = new(4, 6);
            using var response = await viewer.SendAsync(request);
            Check(response.StatusCode == HttpStatusCode.PartialContent &&
                response.Content.Headers.ContentRange is { From: 4, To: 6, Length: 12 } &&
                (await response.Content.ReadAsByteArrayAsync()).SequenceEqual(new byte[] { 4, 5, 6 }));
        }
        await client.ReportAsync(ticket, new(0, 120, false, false, 70, 1), "Start");
        await client.ReportAsync(ticket, new(0, 120, false, false, 70, 1), "Stop");
        Check(handler.Position == 51 && handler.Scans == 0);
        await client.ReportAsync(ticket, new(67.5, 120, true, false, 70, 1), "Stop");
        Check((await client.ResumeAsync()).Items.Single().Resume == 67);

        var state = new ProgressState(67, 120, false, false, 70, 1);
        var reporter = new ProgressReporter(client, ticket, state);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reporter.Failed += () => failed.TrySetResult();
        handler.InvalidRecordResponse = true;
        reporter.Update("TimeUpdate", state with { Position = 77 });
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(6));
        Check(handler.Position == 67);
        await reporter.StopAsync(state with { Position = 89 });
        Check((await client.ResumeAsync()).Items.Single().Resume == 89);

        var rewind = state with { Position = 0, ConfirmedRewind = true };
        await client.ReportAsync(ticket, rewind, "TimeUpdate");
        Check(handler.Position == 89 && handler.Scans == 1);
        await client.ReportAsync(ticket, rewind, "Stop");
        Check(handler.Position == 0);
        await client.ReportAsync(ticket, state with { Position = 1 }, "Stop");
        Check(handler.Position == 1 && (await client.ItemAsync("ep")).Resume == 1);
        var movie = await client.PrepareAsync(new MediaItem { Id = "ep", Type = "Movie" });
        await client.ReportAsync(movie, rewind, "Stop");
        Check(handler.Position == 0 && handler.Scans == 1);

        await CheckDurationScanAsync(source, item, state);

        handler.Id = "changed";
        try
        {
            await new EmbyClient(http, source, "device", true).ViewsAsync();
            throw new InvalidOperationException("Accepted changed server.");
        }
        catch (ServiceException e) when (e.Status == HttpStatusCode.Unauthorized) { }
    }

    private static async Task CheckDurationScanAsync(LibrarySource source, MediaItem item, ProgressState state)
    {
        using var handler = new Server();
        using var http = new HttpClient(handler);
        var client = new EmbyClient(http, source, "device");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.Scan = ct =>
        {
            started.TrySetResult();
            return release.Task.WaitAsync(ct);
        };
        var reporter = new ProgressReporter(client, await client.PrepareAsync(item), state);
        bool failed = false;
        reporter.Failed += () => failed = true;
        try
        {
            reporter.Update("TimeUpdate", state);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(handler.Position == state.Position);
            // Stop must save a confirmed rewind while the duration scan is still pending.
            await reporter.StopAsync(state with { Position = 0, ConfirmedRewind = true })
                .WaitAsync(TimeSpan.FromSeconds(2));
            Check(handler.Position == 0 && handler.Scans == 1 && !failed);
        }
        finally { release.TrySetResult(); }

        handler.Scan = _ => throw new IOException("Metadata scan failed.");
        var next = new ProgressReporter(client, await client.PrepareAsync(item), state);
        next.Failed += () => failed = true;
        await next.StopAsync(state with { Position = 30 });
        Check(handler.Position == 30 && handler.Scans == 2 && !failed);

        handler.Duration = 120;
        await client.ReportAsync(await client.PrepareAsync(item), state, "Stop");
        Check(handler.Position == state.Position && handler.Scans == 2);
    }

    private sealed class Server(string origin = "http://192.168.1.2:8005") : HttpMessageHandler
    {
        public int Scans;
        public int Duration;
        public Func<CancellationToken, Task>? Scan;
        public int Position = 51;
        public string Id = "nas";
        public bool InvalidRecordResponse;
        public List<int> RecommendationPages { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Check(uri.GetLeftPart(UriPartial.Authority) == origin && uri.AbsolutePath.StartsWith("/v/api/v1/"));
            var path = uri.AbsolutePath["/v/api/v1/".Length..];
            if (path is "server/info" or "login") Check(!request.Headers.Contains("Authorization"));
            else Check(request.Headers.GetValues("Authorization").Single() == "session");
            if (path == "media/range/file")
            {
                Check(request.Method == HttpMethod.Get && request.Headers.Range?.ToString() == "bytes=4-6" &&
                    request.Headers.GetValues("Cookie").Single() == "mode=relay");
                var content = new ByteArrayContent([4, 5, 6]);
                content.Headers.ContentRange = new(4, 6, 12);
                return new(HttpStatusCode.PartialContent) { Content = content };
            }
            Check(request.Headers.GetValues("Authx").Single().Contains("&sign="));
            var body = request.Content == null ? default : await request.Content.ReadFromJsonAsync<JsonElement>(ct);
            var ep = new { guid = "ep", type = "Episode", parent_guid = "season", grand_guid = "show", ts = Position };
            if (path == "item/list" && body.TryGetProperty("ancestor_guid", out var parent))
            {
                var types = body.GetProperty("tags").GetProperty("type").EnumerateArray().Select(t => t.GetString());
                string[] expected = parent.GetString() switch
                {
                    "movies" => ["Movie"],
                    "series" => ["TV"],
                    _ => ["Movie", "TV", "Directory", "Video"]
                };
                Check(types.SequenceEqual(expected));
            }
            if (path == "item/list" && body.GetProperty("page_size").GetInt32() == 18)
            {
                Check(body.GetProperty("tags").GetProperty("type").EnumerateArray().Select(t => t.GetString()).SequenceEqual(["Movie", "TV"]));
                int page = body.GetProperty("page").GetInt32();
                RecommendationPages.Add(page);
                var result = new { total = 51, list = new[] { new { guid = $"page-{page}", type = "Movie", poster = "daily.jpg" } } };
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { code = 0, data = result }) };
            }
            if (path == "play/record")
            {
                Check(body.GetProperty("media_guid").GetString() == "file" && body.GetProperty("duration").GetInt32() == 120);
                if (InvalidRecordResponse)
                {
                    InvalidRecordResponse = false;
                    return new(HttpStatusCode.OK) { Content = new StringContent("{") };
                }
                Position = body.GetProperty("ts").GetInt32();
            }
            if (path == "stream")
            {
                Interlocked.Increment(ref Scans);
                if (Scan != null) await Scan(ct);
            }
            object data = path switch
            {
                "server/info" => new { guid = Id },
                "login" when body.GetProperty("password").GetString() == "pw" => new { token = "session" },
                "mediadb/list" => new[] { new { guid = "lib", title = "Shows" } },
                "item/list" => new { total = 1, list = new[] { new { guid = "show", type = "TV", title = "Shows", is_favorite = 1 } } },
                "season/list/show" => new[] { new { guid = "season", type = "Season" } },
                "episode/list/season" or "play/list" => new[] { ep },
                "item/ep" => ep,
                "play/info" => new { media_guid = "file", ts = Position, item = new { duration = Duration } },
                "play/record" => true,
                "stream" => true,
                _ => throw new InvalidOperationException(path)
            };
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { code = 0, data }) };
        }
    }
}
