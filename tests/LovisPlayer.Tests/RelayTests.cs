using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LovisPlayer.Core;

namespace LovisPlayer.Tests;

/// <summary>Only loopback sockets and injected in-memory HTTP handlers are used here.</summary>
public static partial class RelayTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(6);
    private const string Token = "synthetic-credential";
    private static readonly IReadOnlyDictionary<string, string> Headers = new Dictionary<string, string>
    {
        ["X-Emby-Token"] = Token,
        ["Authorization"] = "Bearer local-test"
    };

    public static async Task RunAsync()
    {
        using var viewer = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        { Timeout = Deadline };
        await RangeAsync(viewer);
        await DiskSeekAsync(viewer);
        await PreloadAsync(viewer);
        await ManifestsAsync(viewer);
        await CancelAsync(viewer);
        await TicketAsync();
        await ProgressAsync();
        await BurstAsync();
    }

    private static async Task RangeAsync(HttpClient viewer)
    {
        await using var cdn = new Origin();
        await using var origin = new Origin(cdn.Address);
        await using var relay = new MediaRelay();
        var source = new WebMedia(new Uri(origin.Address, "file.mp4?private=opaque"), Headers);
        string url = relay.Register(source);
        Check(new Uri(url).IsLoopback && !url.Contains("private") && !url.Contains("opaque"), "opaque URL");

        using (var head = await viewer.SendAsync(new HttpRequestMessage(HttpMethod.Head, url)))
        {
            Check(head.StatusCode == HttpStatusCode.OK && head.Content.Headers.ContentLength == 256 &&
                head.Headers.AcceptRanges.Contains("bytes") && (await head.Content.ReadAsByteArrayAsync()).Length == 0, "HEAD");
        }
        using (var slice = await RangeRequestAsync(viewer, url, 10, 44))
        {
            var bytes = await slice.Content.ReadAsByteArrayAsync();
            Check(slice.StatusCode == HttpStatusCode.PartialContent &&
                slice.Content.Headers.ContentRange is { From: 10, To: 44, Length: 256 } &&
                bytes.SequenceEqual(Enumerable.Range(10, 35).Select(n => (byte)n)), "exact 206 bytes and headers");
        }
        using (var suffix = await RangeRequestAsync(viewer, url, null, 2))
        {
            Check((await suffix.Content.ReadAsByteArrayAsync()).SequenceEqual(new byte[] { 254, 255 }), "suffix range");
        }
        using (var outside = await RangeRequestAsync(viewer, url, 333, null))
        {
            Check(outside.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable &&
                outside.Content.Headers.ContentRange is { From: null, Length: 256 } && relay.LastError == 416, "416 range");
        }
        var location = relay.Register(new WebMedia(new Uri(origin.Address, "redirect"), Headers));
        using (var redirected = await RangeRequestAsync(viewer, location, 250, null))
        {
            Check(redirected.StatusCode == HttpStatusCode.PartialContent &&
                (await redirected.Content.ReadAsByteArrayAsync()).Length == 6, "cross-origin range");
        }
        Check(origin.Requests.Count == 5 && origin.Requests.All(x => x.Authorized), "origin authentication");
        Check(cdn.Requests.TryPeek(out var request) && !request.Authorized && request.Range == "bytes=250-", "CDN isolation");
        Check(relay.BytesSent >= 37, "transferred bytes");

        using var invalidHost = new HttpRequestMessage(HttpMethod.Get, url);
        invalidHost.Headers.Host = "localhost";
        using var webPage = new HttpRequestMessage(HttpMethod.Get, url);
        webPage.Headers.Add("Origin", "http://local.test");
        using var ranges = new HttpRequestMessage(HttpMethod.Get, url);
        ranges.Headers.Range = RangeHeaderValue.Parse("bytes=1-2,4-5");
        foreach (var invalid in new[] { invalidHost, webPage, ranges, new HttpRequestMessage(HttpMethod.Post, url),
                     new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(url), "unknown")) })
        {
            using var rejected = await viewer.SendAsync(invalid);
            Check(rejected.StatusCode == HttpStatusCode.NotFound, "reject unregistered paths and invalid requests");
        }
        Check(origin.Requests.Count == 5, "no unintended upstream requests");
        Check(relay.MediaBytesReceived == 43, "HEAD, errors and out-of-range reads must not count as media");
        string sidecar = relay.Register(source, "vtt", subtitle: true);
        _ = await viewer.GetByteArrayAsync(sidecar);
        Check(relay.MediaBytesReceived == 43, "subtitle payload counted as video");
    }

    private static async Task<HttpResponseMessage> RangeRequestAsync(HttpClient viewer, string url, long? start, long? end)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(start, end);
        return await viewer.SendAsync(request);
    }

    private static async Task ManifestsAsync(HttpClient viewer)
    {
        const string media = """
            #EXTM3U
            #EXT-X-TARGETDURATION:6
            #EXT-X-MAP:URI="init.mp4?sig=hidden"
            #EXTINF:6,
            clip.m4s?sig=hidden
            #EXTINF:6,
            https://cdn.test/copy.ts?sig=hidden
            #EXT-X-ENDLIST
            """;
        var calls = new ConcurrentQueue<(string Host, string Path, string? Token, bool Range)>();
        using var upstream = new HttpClient(new Handler((req, _) =>
        {
            var uri = req.RequestUri!;
            string? token = req.Headers.TryGetValues("X-Emby-Token", out var tokens) ? tokens.Single() : null;
            calls.Enqueue((uri.Host, uri.PathAndQuery, token, req.Headers.Range != null));
            HttpResponseMessage result = uri.AbsolutePath switch
            {
                "/redirect" => Redirect("/hls/master.m3u8?api_key=" + Token + "&sig=opaque"),
                "/hls/master.m3u8" => Playlist("""
                    #EXTM3U
                    #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="group",URI="audio.m3u8?sig=hidden"
                    #EXT-X-STREAM-INF:BANDWIDTH=1000
                    video/stream.m3u8?sig=hidden
                    """),
                "/hls/video/stream.m3u8" or "/hls/audio.m3u8" => Playlist(media),
                "/hls/renditions.m3u8" => Playlist("""
                    #EXTM3U
                    #EXT-X-MEDIA:NAME="English,CC",TYPE=SUBTITLES,GROUP-ID="text",URI="subtitles.m3u8"
                    """),
                "/hls/subtitles.m3u8" => Playlist("#EXTM3U\n#EXTINF:6,\nclip.vtt\n#EXT-X-ENDLIST"),
                "/asset" => req.Headers.Range != null ? Playlist(media[..9], HttpStatusCode.PartialContent) : Playlist(media),
                "/hls/legacy.m3u" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(media)) },
                "/range-all" => AllBytes(media),
                "/range-incomplete" => Playlist(media[..9], HttpStatusCode.PartialContent),
                "/other" => Redirect("https://cdn.test/bounce"),
                "/bounce" => Redirect("https://origin.test/back?X-Emby-Token=" + Token),
                "/bad" => Redirect("https://cdn.test/segment?api_key=%73ynthetic-credential"),
                "/bad-manifest" => Playlist("#EXTM3U\nhttps://cdn.test/other?api_key=" + Token),
                "/downgrade" => Redirect("http://cdn.test/unsafe"),
                "/local" => Playlist("#EXTM3U\nfile:///C:/not-a-resource.ts"),
                "/loop" => Redirect("/loop"),
                _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("segment") }
            };
            return Task.FromResult(result);
        }));
        await using var relay = new MediaRelay(upstream);
        string Register(string path, string? extension = null) =>
            relay.Register(new WebMedia(new Uri("https://origin.test/" + path), Headers), extension);
        var masterUrl = Register("redirect");
        string master = await viewer.GetStringAsync(masterUrl);
        Check(!master.Contains("hidden") && !master.Contains("origin.test") && master.Contains("BANDWIDTH=1000"),
            "master rewrite");
        string child = MediaLines(master).Single();
        await viewer.GetStringAsync(AttributeUrl(master));
        string body = await viewer.GetStringAsync(child);
        Check(body == await viewer.GetStringAsync(child), "reuse live playlist links");
        Check(!body.Contains("hidden") && !body.Contains("cdn.test") && !body.Contains(Token), "opaque manifest");
        Check(relay.MediaBytesReceived == 0, "rewritten HLS playlists counted as media");
        foreach (string url in MediaLines(body).Append(AttributeUrl(body)))
        {
            Check(new Uri(url).IsLoopback && await viewer.GetStringAsync(url) == "segment", "relative HLS URI");
        }
        Check(relay.MediaBytesReceived == 7 * (MediaLines(body).Count() + 1), "missing HLS payload");
        Check(calls.Any(c => c.Path == "/hls/master.m3u8?sig=opaque" && c.Token == Token) &&
            calls.Any(c => c.Path == "/hls/video/init.mp4?sig=hidden" && c.Token == Token) &&
            calls.Any(c => c.Path == "/hls/video/clip.m4s?sig=hidden" && c.Token == Token) &&
            calls.Any(c => c.Path == "/hls/audio.m3u8?sig=hidden" && c.Token == Token), "HLS base and signed URL");
        Check(calls.Any(c => c.Host == "cdn.test" && c.Token == null), "cross-origin segment");

        long beforeSubtitles = relay.MediaBytesReceived;
        string masterWithText = await viewer.GetStringAsync(Register("hls/renditions.m3u8"));
        var textSegments = await viewer.GetStringAsync(AttributeUrl(masterWithText));
        Check(await viewer.GetStringAsync(MediaLines(textSegments).Single()) == "segment" &&
            calls.Last().Path == "/hls/clip.vtt" && relay.MediaBytesReceived == beforeSubtitles,
            "segmented HLS subtitles counted as video bytes");

        var legacy = await viewer.GetStringAsync(Register("hls/legacy.m3u"));
        var legacySegment = MediaLines(legacy).First();
        Check(new Uri(legacySegment).IsLoopback && await viewer.GetStringAsync(legacySegment) == "segment" &&
            calls.Last().Path == "/hls/clip.m4s?sig=hidden" && calls.Last().Token == Token, "HLS in generic M3U content");

        var secondLogin = new WebMedia(new Uri("https://origin.test/hls/video/stream.m3u8"),
            new Dictionary<string, string> { ["X-Emby-Token"] = "another-sign-in" });
        string otherBody = await viewer.GetStringAsync(relay.Register(secondLogin));
        string segment = MediaLines(otherBody).First();
        Check(segment != MediaLines(body).First(), "cache isolation by authorization context");
        await viewer.GetStringAsync(segment);
        Check(calls.Last().Token == "another-sign-in", "correct isolated credentials");

        foreach (string hint in new[] { "m3u8", "bin" })
        {
            using var partial = await RangeRequestAsync(viewer, Register("asset", hint), 0, 8);
            string rewritten = await partial.Content.ReadAsStringAsync();
            Check(partial.StatusCode == HttpStatusCode.OK && rewritten.Contains("#EXT-X-ENDLIST") &&
                partial.Content.Headers.ContentLength == Encoding.UTF8.GetByteCount(rewritten), "never rewrite a partial HLS body");
        }
        Check(calls.Where(c => c.Path == "/asset").Select(c => c.Range).SequenceEqual([false, true, false]),
            "skip aliased manifest range and retry by MIME");

        Check((await viewer.GetStringAsync(Register("range-all", "m3u8"))).Contains("#EXT-X-ENDLIST"),
            "accept 206 containing the full playlist");
        await viewer.GetStringAsync(Register("other"));
        Check(calls.Last().Path == "/back" && calls.Last().Token is null, "credential stripping survives bounce");
        foreach (string invalid in new[] { "bad", "bad-manifest", "downgrade", "local", "loop", "range-incomplete" })
        {
            using var blocked = await viewer.GetAsync(Register(invalid));
            Check(blocked.StatusCode == HttpStatusCode.BadGateway, "unsafe or looping upstream");
        }
        Check(calls.All(c => !c.Path.Contains(Token) && (c.Host != "cdn.test" || c.Token == null)), "no credential forwarding");
    }

    private static HttpResponseMessage AllBytes(string text)
    {
        var response = Playlist(text, HttpStatusCode.PartialContent);
        int size = Encoding.UTF8.GetByteCount(text);
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, size - 1, size);
        return response;
    }

    private static string[] MediaLines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(line => !line.StartsWith('#')).ToArray();
    private static string AttributeUrl(string text) => text.Split("URI=\"", 2)[1].Split('"', 2)[0];
    private static HttpResponseMessage Redirect(string url) => new(HttpStatusCode.Redirect)
    { Headers = { Location = new Uri(url, UriKind.RelativeOrAbsolute) } };
    private static HttpResponseMessage Playlist(string text, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(text, Encoding.UTF8, "application/vnd.apple.mpegurl") };

    private static async Task CancelAsync(HttpClient viewer)
    {
        foreach (bool dispose in new[] { false, true })
        {
            var waiting = Signal();
            var cancelled = Signal();
            using var source = new HttpClient(new Handler(async (_, ct) =>
            {
                waiting.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, ct); }
                finally { cancelled.TrySetResult(); }
                return new HttpResponseMessage(HttpStatusCode.OK);
            }));
            await using var relay = new MediaRelay(source);
            var file = new WebMedia(new Uri("https://wait.test/video"));
            using var abort = new CancellationTokenSource();
            var pending = viewer.GetAsync(relay.Register(file), abort.Token);
            await waiting.Task.WaitAsync(Deadline);
            if (dispose) await relay.DisposeAsync().AsTask().WaitAsync(Deadline);
            else abort.Cancel();
            await cancelled.Task.WaitAsync(Deadline);
            // The upstream is already gone. Prevent HttpClient retrying a closed loopback port on Windows.
            if (dispose) abort.Cancel();
            try { using var response = await pending; }
            catch (Exception e) when (e is OperationCanceledException or HttpRequestException) { }
            await relay.DisposeAsync();
            try { relay.Register(file); }
            catch (ObjectDisposedException) { continue; }
            throw new InvalidOperationException("Disposed media relay accepted a new registration.");
        }
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly ProgressState Initial = new(0.5, 100, false, false, 55, 1, 2, 3);
    private static readonly PlaybackTicket Ticket = new("item", new MediaSource { Id = "media" }, "play",
        new WebMedia(new Uri("https://origin.test/file")), [], false);
    private static EmbyClient Client(HttpClient http) => new(http, new LibrarySource
    {
        Address = "https://origin.test/emby/",
        Kind = SourceKind.Emby,
        UserId = "user",
        Secret = Token
    }, "fixture");

    private static async Task TicketAsync()
    {
        async Task<PlaybackTicket> Prepare(string address, bool transcode = false)
        {
            using var stub = new HttpClient(new Handler((request, _) =>
            {
                Check(request.RequestUri!.Host == "origin.test", "playback API stays on the origin");
                var media = new MediaSource
                {
                    Id = "media",
                    SupportsDirectPlay = !transcode,
                    SupportsDirectStream = !transcode,
                    DirectStreamUrl = transcode ? null : address,
                    TranscodingUrl = transcode ? address : null,
                    MediaStreams =
                    [
                        Track(1, "/emby/text.vtt?X-Emby-Token=" + Token),
                        Track(2, "https://cdn.test/s.vtt?sig=x%2By"),
                        Track(3, "https://cdn.test/unsafe?api_key=" + Token),
                        Track(4, "http://cdn.test/no-tls.vtt"),
                        Track(5, "file:///C:/not-a-track.vtt")
                    ]
                };
                var info = new PlaybackInfo { PlaySessionId = "session", MediaSources = [media] };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(info), Encoding.UTF8, "application/json")
                });
            }));
            return await Client(stub).PrepareAsync(new MediaItem { Id = "item" });
        }

        static MediaTrack Track(int index, string url) =>
            new() { Type = "Subtitle", Codec = "vtt", Index = index, IsExternal = true, DeliveryUrl = url };

        var local = await Prepare("/emby/v.mp4?api_key=" + Token + "&sig=a%2Bb&X-Emby-Token=" + Token +
            "&token=cdn&access_token=%73ynthetic-credential&sig=c%3D");
        Check(local.Media.Address.PathAndQuery == "/emby/v.mp4?sig=a%2Bb&token=cdn&sig=c%3D" &&
            local.Media.Headers["X-Emby-Token"] == Token, "header-only Emby token, preserved signed arguments");
        Check(local.Subtitles.Count == 2 && local.Subtitles[0].Media.Address.Query == "" &&
            local.Subtitles[0].Media.Headers["X-Emby-Token"] == Token && local.Subtitles[1].Media.Headers.Count == 0,
            "isolate optional subtitles and skip bad URLs");
        var external = await Prepare("https://cdn.test/v.mp4?sig=cdn");
        Check(external.Media.Address.Host == "cdn.test" && external.Media.Headers.Count == 0, "external signed URL");
        var transcoded = await Prepare("https://origin.test:444/hls.m3u8?sig=cdn", true);
        Check(transcoded.Transcoding && transcoded.Media.Headers.Count == 0, "alternate port is a different origin");

        foreach (string invalid in new[] { "https://cdn.test/v?token=" + Token, "https://name@origin.test/track",
                     "http://cdn.test/video", "//cdn.test/video", "file:///C:/not-a-resource" })
        {
            try { await Prepare(invalid); }
            catch (InvalidDataException) { continue; }
            throw new InvalidOperationException("Unsafe stream URL accepted.");
        }
    }

    private static async Task ProgressAsync()
    {
        var started = Signal();
        var go = Signal();
        var paused = Signal();
        var resume = Signal();
        var events = new ConcurrentQueue<(string Path, JsonElement Body)>();
        using var http = new HttpClient(new Handler(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct));
            events.Enqueue((path, body));
            Check(request.Method == HttpMethod.Post && request.Headers.GetValues("X-Emby-Token").Single() == Token,
                "Emby request");
            if (path.EndsWith("/Playing", StringComparison.Ordinal))
            {
                started.TrySetResult();
                await go.Task.WaitAsync(ct);
            }
            if (path.EndsWith("/Progress", StringComparison.Ordinal))
            {
                paused.TrySetResult();
                await resume.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }));
        int failed = 0;
        var reporter = new ProgressReporter(Client(http), Ticket, Initial with { Speed = double.NaN, Volume = double.NaN });
        reporter.Failed += () => Interlocked.Increment(ref failed);
        await started.Task.WaitAsync(Deadline);
        reporter.Update("Pause", Initial with { Position = 2.25, Paused = true });
        Check(events.Count == 1, "progress must wait for Start");
        go.TrySetResult();
        await paused.Task.WaitAsync(Deadline);
        reporter.Update("TimeUpdate", Initial);
        var first = reporter.StopAsync(Initial with { Position = 37.5 });
        var second = reporter.StopAsync(Initial);
        reporter.Update("VolumeChange", Initial);
        resume.TrySetResult();
        await Task.WhenAll(first, second).WaitAsync(Deadline);
        await reporter.StopAsync(Initial);
        var posted = events.ToArray();
        Check(posted.Select(x => x.Path).SequenceEqual([
            "/emby/Sessions/Playing", "/emby/Sessions/Playing/Progress", "/emby/Sessions/Playing/Stopped"]),
            "ordered Start, Progress and single Stop");
        Check(failed == 1 && posted[0].Body.GetProperty("PlaybackRate").GetDouble() == 1 &&
            posted[0].Body.GetProperty("VolumeLevel").GetInt32() == 0, "failed progress does not block Stop");
        Check(posted[1].Body.GetProperty("EventName").GetString() == "Pause" &&
            posted[1].Body.GetProperty("IsPaused").GetBoolean(), "pause event");
        Check(posted[2].Body.GetProperty("PositionTicks").GetInt64() == 375_000_000L &&
            posted[2].Body.GetProperty("PlaySessionId").GetString() == "play" &&
            posted[2].Body.GetProperty("AudioStreamIndex").GetInt32() == 2 &&
            posted[2].Body.GetProperty("SubtitleStreamIndex").GetInt32() == 3, "first final sample");

        http.Dispose();
        var closing = new ProgressReporter(Client(http), Ticket, Initial);
        await closing.StopAsync(Initial).WaitAsync(Deadline);
    }

    private static async Task BurstAsync()
    {
        var release = Signal();
        var latest = Signal();
        var samples = new ConcurrentQueue<long>();
        using var http = new HttpClient(new Handler(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/Playing", StringComparison.Ordinal))
                await release.Task.WaitAsync(ct);
            else if (request.RequestUri.AbsolutePath.EndsWith("/Progress", StringComparison.Ordinal))
            {
                var data = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct));
                var current = data.GetProperty("PositionTicks").GetInt64() / TimeSpan.TicksPerSecond;
                samples.Enqueue(current);
                if (current == 64) latest.TrySetResult();
            }
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }));
        var reporter = new ProgressReporter(Client(http), Ticket, Initial);
        for (int i = 1; i <= 64; i++) reporter.Update("TimeUpdate", Initial with { Position = i });
        release.TrySetResult();
        await latest.Task.WaitAsync(Deadline);
        await reporter.StopAsync(Initial);
        Check(samples.Count <= 8 && samples.SequenceEqual(samples.Order()) && samples.Last() == 64, "bounded event queue");
    }

    private static void Check(bool ok, string feature)
    {
        if (!ok) throw new InvalidOperationException("Media relay: " + feature);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }

    // Two independent upstream ports exercise real TCP ranges, Content-Range headers and origin boundaries.
    private sealed class Origin : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly TcpListener _socket = new(IPAddress.Loopback, 0);
        private readonly Task _task;
        public ConcurrentQueue<(string? Range, bool Authorized)> Requests { get; } = new();
        public Uri Address { get; }

        public Origin(Uri? redirect = null)
        {
            _socket.Start();
            Address = new Uri($"http://127.0.0.1:{((IPEndPoint)_socket.LocalEndpoint).Port}/");
            _task = ServeAsync(redirect, _stop.Token);
        }

        private async Task ServeAsync(Uri? redirect, CancellationToken ct)
        {
            try
            {
                while (true)
                {
                    using var client = await _socket.AcceptTcpClientAsync(ct);
                    var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
                    string line = await reader.ReadLineAsync(ct) ?? "";
                    string? range = null;
                    bool authorized = false;
                    while (await reader.ReadLineAsync(ct) is { Length: > 0 } header)
                    {
                        int index = header.IndexOf(':');
                        string name = header[..index].ToLowerInvariant();
                        if (name == "range") range = header[(index + 1)..].Trim();
                        if (name is "x-emby-token" or "authorization") authorized = true;
                    }
                    Requests.Enqueue((range, authorized));
                    const int size = 256;
                    int start = 0, end = size - 1;
                    string status = "200 OK", extra = "";
                    if (line.Contains("/redirect") && redirect != null)
                    {
                        status = "307 Temporary Redirect";
                        extra = $"Location: {redirect}content\r\n";
                        end = -1;
                    }
                    else if (range != null)
                    {
                        var item = RangeHeaderValue.Parse(range).Ranges.Single();
                        start = (int)(item.From ?? size - item.To!.Value);
                        if (item.From.HasValue && item.To.HasValue) end = (int)item.To.Value;
                        status = start > end ? "416 Range Not Satisfiable" : "206 Partial Content";
                        extra = start > end ? $"Content-Range: bytes */{size}\r\n" : $"Content-Range: bytes {start}-{end}/{size}\r\n";
                    }
                    int length = Math.Max(0, end - start + 1);
                    string reply = $"HTTP/1.1 {status}\r\nConnection: close\r\nAccept-Ranges: bytes\r\n{extra}Content-Length: {length}\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(reply), ct);
                    if (!line.StartsWith("HEAD", StringComparison.Ordinal) && length != 0)
                        await stream.WriteAsync(Enumerable.Range(start, length).Select(i => (byte)i).ToArray(), ct);
                }
            }
            catch (Exception ex) when (ct.IsCancellationRequested && ex is OperationCanceledException or ObjectDisposedException or SocketException) { }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _socket.Stop();
            await _task;
            _stop.Dispose();
        }
    }
}
