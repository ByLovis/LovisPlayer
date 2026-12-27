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
        var source = await FnTvClient.LoginAsync(http, "192.168.1.2", "test", "pw", "device");
        Check(source.IsFnTv && source.Secret == "session" && source.Address == "http://192.168.1.2:8005/");
        var client = new EmbyClient(http, source, "device", true);
        Check((await client.ViewsAsync()).Single().Id == "lib");
        Check((await client.ItemsAsync(new(Parent: "lib"))).Items.Single().IsSeries);
        Check((await client.ItemsAsync(new(Search: "absent"))).TotalRecordCount == 0);
        Check((await client.ItemsAsync(new(Search: "SHOW"))).TotalRecordCount == 1);
        Check((await client.EpisodesAsync("show", null)).Items.Single().SeriesId == "show");
        Check((await client.ResumeAsync()).Items.Single().Resume == 51);
        var item = await client.ItemAsync("ep");
        Check(item.Resume == 51 && item.SeasonId == "season");
        var ticket = await client.PrepareAsync(item);
        Check(ticket.Media.Address.AbsolutePath == "/v/api/v1/media/range/file" &&
            ticket.Media.Headers["Authorization"] == "session" && !ticket.Media.Address.Query.Any());
        await client.ReportAsync(ticket, new(0, 120, false, false, 70, 1), "Start");
        Check(handler.Position == 51);
        await client.ReportAsync(ticket, new(67.5, 120, true, false, 70, 1), "Stop");
        Check((await client.ResumeAsync()).Items.Single().Resume == 67);
        handler.Id = "changed";
        try
        {
            await new EmbyClient(http, source, "device", true).ViewsAsync();
            throw new InvalidOperationException("Accepted changed server.");
        }
        catch (ServiceException e) when (e.Status == HttpStatusCode.Unauthorized) { }
    }

    private sealed class Server : HttpMessageHandler
    {
        public int Position = 51;
        public string Id = "nas";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Check(uri.Host == "192.168.1.2" && uri.Port == 8005 && uri.AbsolutePath.StartsWith("/v/api/v1/"));
            var path = uri.AbsolutePath["/v/api/v1/".Length..];
            Check(request.Headers.GetValues("Authx").Single().Contains("&sign="));
            if (path is "server/info" or "login") Check(!request.Headers.Contains("Authorization"));
            else Check(request.Headers.GetValues("Authorization").Single() == "session");
            var body = request.Content == null ? default : await request.Content.ReadFromJsonAsync<JsonElement>(ct);
            var ep = new { guid = "ep", type = "Episode", parent_guid = "season", grand_guid = "show", ts = Position };
            if (path == "play/record")
            {
                Check(body.GetProperty("media_guid").GetString() == "file" && body.GetProperty("duration").GetInt32() == 120);
                Position = body.GetProperty("ts").GetInt32();
            }
            object data = path switch
            {
                "server/info" => new { guid = Id },
                "login" when body.GetProperty("password").GetString() == "pw" => new { token = "session" },
                "mediadb/list" => new[] { new { guid = "lib", title = "Shows" } },
                "item/list" => new { total = 1, list = new[] { new { guid = "show", type = "TV", title = "Shows" } } },
                "season/list/show" => new[] { new { guid = "season", type = "Season" } },
                "episode/list/season" or "play/list" => new[] { ep },
                "item/ep" => ep,
                "play/info" => new { media_guid = "file", ts = Position },
                "play/record" => true,
                _ => throw new InvalidOperationException(path)
            };
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { code = 0, data }) };
        }
    }
}
