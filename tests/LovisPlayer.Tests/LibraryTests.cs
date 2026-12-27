using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml;
using LovisPlayer.Core;

namespace LovisPlayer.Tests;

/// <summary>Offline tests. No connections, credentials, profile, hardware or pre-existing files are required.</summary>
public static class LibraryTests
{
    public static async Task RunAsync()
    {
        Paths();
        await LocalAsync();
        await WebDavAsync();
        await OpenListAsync();
        await OpenListRefreshAsync();
        await ManifestDirectoryAsync();
        await PlaylistAsync();
        await ErrorsAsync();
        await StreamFilesAsync();
        await SidecarReadsAsync();
    }

    private static void Paths()
    {
        Ensure(FileLibrary.IsMedia("https://media.test/movie.MKV?sig=123.txt"), "URL extension");
        Ensure(FileLibrary.IsMedia("电视剧第12集.M2Ts") && FileLibrary.IsSubtitle("EP.03.zh-Hans.ASS"), "extensions");
        Ensure(FileLibrary.IsPlaylist("list.M3U") && FileLibrary.IsMedia("track.m3u8") &&
            FileLibrary.IsPlaylist("https://site.test/list.M3U8?sig=123") && !FileLibrary.IsPlaylist("list.m3u8.mp4"),
            "manifest type");
        Ensure(FileLibrary.Parent("/电影/2026/第 1 集") == "/电影/2026" && FileLibrary.Parent("/电影") == "/", "parent");
        Ensure(FileLibrary.Parent("/") == "/" && FileLibrary.Parent("https://test.invalid/file.mkv") == "/", "root");
        foreach (string protocol in new[] { "https", "http", "rtsp", "rtsps", "rtmp", "rtmps", "ftp", "ftps" })
            Ensure(FileLibrary.IsStream($"{protocol}://media.test/流?x=y"), protocol);
        foreach (string invalid in new[] { "file:///C:/test", @"\\server\share", "edl://test", "cmd:run",
                     "https://name@media.test/", "https://media.test/\r\nX: y", "data:text/plain,hi", "memory://sample" })
            Ensure(!FileLibrary.IsStream(invalid), "unsafe protocol");
    }

    private static async Task LocalAsync()
    {
        string baseDir = Path.GetFullPath(AppContext.BaseDirectory);
        string work = Path.Combine(baseDir, "LovisFiles-" + Guid.NewGuid().ToString("N"));
        var root = Directory.CreateDirectory(work);
        var library = new FileLibrary();
        var folder = new LibrarySource { Kind = SourceKind.Folder, Address = work };
        try
        {
            foreach (string path in new[] { "剧集", "Beta/BDMV", "Gamma/VIDEO_TS" })
                root.CreateSubdirectory(path);
            foreach (string name in new[] { "剧集/试播集.mkv", "剧集/poster.jpg", "Beta/BDMV/index.bdmv",
                         "Gamma/VIDEO_TS/VIDEO_TS.IFO", "演示.iso", "video2.mkv", "video10.mp4", "video2-poster.jpg",
                         "video2.sub", "video2.idx", "video2.简中.ass", "video2.mkv.zh-Hans.srt", "video2.danmaku.xml",
                         "video20.srt", "video10.srt", "video2.xml", "video2.json", "notes.txt", "video10.nfo" })
                await File.WriteAllTextAsync(Path.Combine(work, name), "x");

            await File.WriteAllTextAsync(Path.Combine(work, "video2.nfo"), """
                <movie>
                  <title>标题 &amp; Title</title><year>2026</year><plot>第一章</plot>
                  <ratings><rating default="true" max="100"><value>85</value></rating></ratings>
                  <genre>科幻</genre><genre>剧情</genre><runtime>121</runtime>
                  <director>导演</director><actor><name>演员</name><role>角色</role></actor>
                </movie>
                """);
            var items = await library.BrowseAsync(folder);
            Ensure(items.Count == 6 && items[0].IsFolder && items[0].Name == "剧集", "visible folders first");
            Ensure(items.Where(e => e.Name.StartsWith("video", StringComparison.Ordinal)).Select(e => e.Name)
                .SequenceEqual(["video2.mkv", "video10.mp4"]), "natural ordering");
            Ensure(items.Count(i => i.IsDisc && i.IsPlayable) == 3, "disc directory and ISO detection");
            Ensure(items[0].Poster == Path.Combine(work, "剧集", "poster.jpg"), "child poster");
            var episode = items.Single(e => e.Name == "video2.mkv");
            Ensure(episode.Subtitles.Count == 3 && episode.Subtitles.Contains("/video2.idx") &&
                !episode.Subtitles.Contains("/video2.sub") && !episode.Subtitles.Contains("/video20.srt"), "subtitle grouping");
            Ensure(episode.Poster == Path.Combine(work, "video2-poster.jpg") && episode.Subtitles.All(FileLibrary.IsSubtitle),
                "poster, ignoring XML/JSON files");
            var metadata = await library.ReadMetadataAsync(folder, episode);
            Ensure(metadata is
            {
                Name: "标题 & Title", ProductionYear: 2026, CommunityRating: 8.5, Genres.Length: 2,
                People.Length: 2, Overview: "第一章", Type: "Movie"
            } && metadata.RunTimeTicks == TimeSpan.FromMinutes(121).Ticks, "NFO");
            var nfo = Path.Combine(work, "video2.nfo");
            await File.WriteAllTextAsync(nfo, "<episodedetails><title>新章</title><season>2</season><episode>7</episode></episodedetails>\nhttps://meta.test/");
            Ensure(await library.ReadMetadataAsync(folder, episode) is { EpisodeNumber: "S02E07", Name: "新章" }, "combination NFO");
            await File.WriteAllTextAsync(nfo, "https://meta.test/");
            Ensure(await library.ReadMetadataAsync(folder, episode) is null, "plain URL NFO");
            string nested = (await library.BrowseAsync(folder, items[0].Path)).Single().Path;
            var resource = await library.ResolveAsync(folder, nested);
            Ensure(resource.Address == Path.Combine(work, "剧集", "试播集.mkv") && resource.Headers.Count == 0, "resolve local");
            Ensure((await library.BrowseAsync(folder, "/Beta")).Single().IsDisc, "BDMV child marker");
            Ensure((await library.BrowseAsync(folder, "/Beta/BDMV")).First().IsDisc, "BDMV root");
            foreach (var name in new[] { "Gamma/VIDEO_TS/VIDEO_TS.VOB", "Gamma/VIDEO_TS/vts_01_0.vob",
                         "Gamma/VIDEO_TS/VTS_01_1.VOB", "Gamma/VIDEO_TS/VTS_02_3.VOB", "Beta/BDMV/00001.M2TS" })
                await File.WriteAllTextAsync(Path.Combine(work, name), "x");
            var dvdSource = new LibrarySource { Kind = SourceKind.Folder, Address = Path.Combine(work, "Gamma", "VIDEO_TS") };
            var dvd = (await library.BrowseAsync(dvdSource)).Single();
            Ensure(dvd is { IsDisc: true, Path: "/", IsPlayable: true } &&
                (await library.ResolveAsync(dvdSource, dvd.Path)).Address == dvdSource.Address, "DVD title without segments");
            Ensure((await library.BrowseAsync(folder, "/Beta/BDMV")).Single().IsDisc, "BDMV title without segments");
            await File.WriteAllTextAsync(Path.Combine(dvdSource.Address, "bonus.vob"), "x");
            Ensure((await library.BrowseAsync(dvdSource)).Count(e => e.IsPlayable) == 2, "preserve standalone bonus");
            root.CreateSubdirectory("Loose/VIDEO_TS");
            await File.WriteAllTextAsync(Path.Combine(work, "Loose/VIDEO_TS/VTS_01_1.VOB"), "x");
            Ensure((await library.BrowseAsync(folder, "/Loose/VIDEO_TS")).Single() is { IsDisc: false, IsPlayable: true },
                "loose VOB without marker");

            await File.WriteAllTextAsync(Path.Combine(work, "video2.nfo"),
                "<!DOCTYPE movie [<!ENTITY name 'invalid'>]><movie><title>&name;</title></movie>");
            await ExpectAsync<XmlException>(() => library.ReadMetadataAsync(folder, episode), "NFO DTD disabled");
            foreach (var path in new[] { "/..", "/../clip.mkv", "/x/../clip.mkv", "/x/.. /clip.mkv", "//host/a", "/a.mkv:s",
                         @"\server\file", "C:/Windows/file", "x//file", "x/\r/file", "/NUL.mp4", "/COM1 .ts", "/movie.srt:secret" })
                await ExpectAsync<InvalidDataException>(() => library.ResolveAsync(folder, path), "invalid path");

            var playlistPath = Path.Combine(work, "剧集", "连播.m3u");
            await File.WriteAllTextAsync(playlistPath, """
                #EXTM3U
                #EXTINF:-1,第十集
                ../video10.mp4
                #EXTINF:-1,首集
                试播集.mkv
                ../../escape.mkv
                \\outside.example\other\movie.mkv
                file:///C:/test.mkv
                """);
            var sequence = await library.BrowseAsync(folder, "/剧集/连播.m3u");
            Ensure(sequence.Count == 2 && sequence[0].Path == "/video10.mp4" && sequence[1].Path == nested, "folder M3U");
            await File.WriteAllTextAsync(playlistPath, "#EXTM3U\n试播集.mkv\n..\\video2.mkv\nedl://input.mp4");
            var localList = new LibrarySource { Kind = SourceKind.Playlist, Address = playlistPath };
            var entries = await library.BrowseAsync(localList);
            Ensure(entries.Count == 2 && entries[0].Path == resource.Address, "local M3U");
            Ensure((await library.ResolveAsync(localList, entries[0].Path)).Address == resource.Address, "resolve local M3U");
            await File.WriteAllTextAsync(playlistPath, "#EXTM3U\r\n试播集.mkv", Encoding.Unicode);
            Ensure((await library.BrowseAsync(localList)).Single().Path == resource.Address, "UTF-16 M3U");
            await File.WriteAllTextAsync(playlistPath, "#EXTM3U\n#EXT-X-TARGETDURATION:8\n#EXTINF:7,\npart01.ts");
            var hls = (await library.BrowseAsync(localList)).Single();
            Ensure(hls.IsPlayable && (await library.ResolveAsync(localList, hls.Path)).Address == playlistPath,
                "local HLS .m3u opens its own manifest");
            await ExpectAsync<InvalidDataException>(() => library.ResolveAsync(localList, Path.Combine(work, "other.m3u")),
                "do not treat arbitrary local .m3u files as stream targets");
            var channels = Path.Combine(work, "剧集", "频道.M3U8");
            await File.WriteAllTextAsync(channels, "#EXTM3U\n#EXTINF:-1,晨间\nhttps://tv.test/morning.m3u8\n试播集.mkv");
            var list = (await library.BrowseAsync(folder, "/剧集")).Single(e => e.Name == "频道.M3U8");
            Ensure(list is { IsPlaylist: true, IsPlayable: false }, "directory M3U8 deferred until opened");
            var programs = await library.BrowseAsync(folder, list.Path);
            Ensure(programs.Count == 2 && programs[0] is { IsPlayable: true, Title: "晨间", Path: "https://tv.test/morning.m3u8" }
                && programs[1].Path == nested, "directory multi-channel M3U8");
            await File.WriteAllTextAsync(channels, "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=900000\nother.m3u8");
            var master = (await library.BrowseAsync(folder, list.Path)).Single();
            Ensure(master.IsPlayable && master.Path == list.Path &&
                (await library.ResolveAsync(folder, master.Path)).Address == channels, "local master manifest");
            await File.WriteAllTextAsync(playlistPath, "<html><body>登录</body></html>");
            await ExpectAsync<InvalidDataException>(() => library.BrowseAsync(localList), "ignore login HTML");
            await File.WriteAllTextAsync(Path.Combine(work, "剧集", "试播集.strm"), "https://cdn.test/preview.mp4");
            var pointer = await library.ResolveAsync(folder, "/剧集/试播集.strm");
            Ensure(pointer.Address == "https://cdn.test/preview.mp4" && pointer.Headers.Count == 0, "local STRM");
        }
        finally
        {
            if (root.FullName == work && root.Parent?.FullName == Path.TrimEndingDirectorySeparator(baseDir) &&
                !root.Attributes.HasFlag(FileAttributes.ReparsePoint)) root.Delete(recursive: true);
        }
    }

    private static async Task WebDavAsync()
    {
        var source = new LibrarySource
        {
            Kind = SourceKind.WebDav,
            Address = "https://dav.test/prefix/dav",
            UserName = "用 户",
            Secret = "口:令",
            Root = "/影 库"
        };
        string expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("用 户:口:令"));
        using var http = new HttpClient(new Handler(async (request, ct) =>
        {
            Ensure(request.Method.Method == "PROPFIND" && request.Headers.GetValues("Depth").Single() == "1" &&
                request.Headers.Authorization?.ToString() == expected, "DAV request");
            Ensure(request.RequestUri!.AbsoluteUri == "https://dav.test/prefix/dav/%E5%BD%B1%20%E5%BA%93/S01/",
                "DAV subdirectory encoding");
            Ensure((await request.Content!.ReadAsStringAsync(ct)).Contains("resourcetype"), "DAV property request");
            return XmlResponse("""
                <?xml version="1.0" encoding="utf-8"?>
                <D:multistatus xmlns:D="DAV:">
                  <D:response><D:href>/prefix/dav/影%20库/S01/</D:href>
                    <D:propstat><D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop></D:propstat></D:response>
                  <D:response><D:href>/prefix/dav/影%20库/S01/下一季</D:href>
                    <D:propstat><D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop></D:propstat></D:response>
                  <D:response><D:href>https://dav.test/prefix/dav/影%20库/S01/Ep%201%23%2520%2B%3F.mkv</D:href>
                    <D:propstat><D:status>HTTP/1.1 404 Not Found</D:status><D:prop><D:getcontentlength>1</D:getcontentlength></D:prop></D:propstat>
                    <D:propstat><D:prop><D:getcontentlength>9876543210</D:getcontentlength>
                      <D:getlastmodified>Tue, 15 Nov 1994 08:12:31 GMT</D:getlastmodified></D:prop>
                      <D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response>
                  <D:response><D:href>Ep%201%23%2520%2B%3F.zh.srt</D:href><D:propstat><D:prop/></D:propstat></D:response>
                  <D:response><D:href>Ep%201%23%2520%2B%3F.jpg</D:href><D:propstat><D:prop/></D:propstat></D:response>
                  <D:response><D:href>https://other.test/prefix/dav/影%20库/S01/not.mp4</D:href><D:propstat><D:prop/></D:propstat></D:response>
                  <D:response><D:href>/prefix/dav/影%20库/S011/not.mp4</D:href><D:propstat><D:prop/></D:propstat></D:response>
                  <D:response><D:href>nested/../wrong.mkv</D:href><D:propstat><D:prop/></D:propstat></D:response>
                  <D:response><D:href>nested/%2e%2e/wrong.mkv</D:href><D:propstat><D:prop/></D:propstat></D:response>
                  <D:response><D:href>bad%2Fsub.mkv</D:href><D:propstat><D:prop/></D:propstat></D:response>
                  <D:response><D:href>bad%5Csub.mkv</D:href><D:propstat><D:prop/></D:propstat></D:response>
                  <D:response><D:href>/elsewhere.mkv</D:href><D:propstat><D:prop/></D:propstat></D:response>
                  <D:response><D:href>missing.mkv</D:href><D:propstat><D:status>HTTP/1.1 404</D:status><D:prop/></D:propstat></D:response>
                </D:multistatus>
                """);
        }));
        var library = new FileLibrary(http);
        var rows = await library.BrowseAsync(source, "/S01");
        Ensure(rows.Count == 2 && rows[0].IsFolder && rows[1].Path == "/S01/Ep 1#%20+?.mkv", "DAV direct children");
        Ensure(rows[1] is { Size: 9876543210, Modified.Year: 1994, Subtitles.Count: 1, Poster: null, PosterPath: not null },
            "DAV metadata");
        var target = await library.ResolveAsync(source, rows[1].Path);
        Ensure(target.Address.EndsWith("/S01/Ep%201%23%2520%2B%3F.mkv", StringComparison.Ordinal) &&
            target.Headers["Authorization"] == expected, "DAV escaped resource");
        Ensure((await library.ResolveAsync(source, "https://cdn.test/out.mp4")).Headers.Count == 0, "DAV isolate origin");
    }

    private static async Task OpenListAsync()
    {
        var source = new LibrarySource
        {
            Kind = SourceKind.OpenList,
            Address = "https://open.test/op/",
            Secret = "sample-token",
            Root = "/中文 1"
        };
        int pages = 0;
        using var http = new HttpClient(new Handler(async (request, ct) =>
        {
            Ensure(request.Method == HttpMethod.Post && request.Headers.GetValues("Authorization").Single() == source.Secret,
                "gateway authorization");
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var json = body.RootElement;
            if (request.RequestUri!.AbsolutePath == "/op/api/fs/list")
            {
                int page = json.GetProperty("page").GetInt32();
                Ensure(json.GetProperty("path").GetString() == "/中文 1/电影" && page == ++pages &&
                    !json.GetProperty("refresh").GetBoolean(), "gateway pagination without forced refresh");
                return page == 1 ? Response("""
                    {"code":200,"data":{"total":4,"content":[{"name":"第10集.mkv","size":321},{"name":"../bad.mp4"}]}}
                    """) : Response("""
                    {"code":200,"data":{"total":"4","content":[{"name":"第2集 #.mkv","size":123,"thumb":"/cover.jpg"},{"name":"更多","is_dir":true}]}}
                    """);
            }
            Ensure(request.RequestUri.AbsolutePath == "/op/api/fs/get", "gateway resolve route");
            return json.GetProperty("path").GetString() == "/中文 1/电影/第2集 #.mkv" ? Response("""
                {"code":200,"data":{"raw_url":"https://cdn.test/signed.mp4?s=a%2Bb","header":"do not forward"}}
                """) : Response("""{"code":200,"data":{"sign":"x+y="}}""");
        }));
        var library = new FileLibrary(http);
        var rows = await library.BrowseAsync(source, "/电影");
        Ensure(pages == 2 && rows.Count == 3 && rows[0].IsFolder && rows[1].Title == "第2集 #" &&
            rows[1].Poster == "https://open.test/cover.jpg", "gateway catalog");
        var target = await library.ResolveAsync(source, rows[1].Path);
        Ensure(target.Address == "https://cdn.test/signed.mp4?s=a%2Bb" && target.Headers.Count == 0, "gateway external token isolation");
        var signed = await library.ResolveAsync(source, "/name #.mkv");
        Ensure(signed.Address.EndsWith("/name%20%23.mkv?sign=x%2By%3D", StringComparison.Ordinal), "gateway signed fallback");
    }

    private static async Task OpenListRefreshAsync()
    {
        var source = new LibrarySource { Kind = SourceKind.OpenList, Address = "https://open.test/" };
        var requests = new List<(int Page, bool Refresh)>();
        using var pages = new HttpClient(new Handler(async (request, ct) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var json = body.RootElement;
            int page = json.GetProperty("page").GetInt32();
            requests.Add((page, json.GetProperty("refresh").GetBoolean()));
            return Response(page == 1 ? """{"code":200,"data":{"total":2,"content":[{"name":"new.mkv"}]}}"""
                : """{"code":200,"data":{"total":2,"content":[{"name":"second.mkv"}]}}""");
        }));
        var items = await new FileLibrary(pages).BrowseAsync(source, refresh: true);
        Ensure(items.Count == 2 && requests.SequenceEqual([(1, true), (2, false)]),
            "refresh only the first gateway page");

        foreach (int status in new[] { 400, 403, 405, 422, 500, 501, 401, 429 })
        {
            var calls = new List<bool>();
            using var http = new HttpClient(new Handler(async (request, ct) =>
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                bool refresh = body.RootElement.GetProperty("refresh").GetBoolean();
                calls.Add(refresh);
                if (!refresh) return Response("""{"code":200,"data":{"total":1,"content":[{"name":"cached.mp4"}]}}""");
                return status is 405 or 501 ? new HttpResponseMessage((HttpStatusCode)status)
                    : Response(JsonSerializer.Serialize(new { code = status }));
            }));
            var library = new FileLibrary(http);
            if (status is 401 or 429)
            {
                await ExpectAsync<ServiceException>(() => library.BrowseAsync(source, refresh: true), "auth or rate limit");
                Ensure(calls.SequenceEqual([true]), "do not retry auth errors or rate limits");
            }
            else
            {
                var cached = await library.BrowseAsync(source, refresh: true);
                Ensure(cached.Single().Name == "cached.mp4" && calls.SequenceEqual([true, false]),
                    "ordinary list fallback on rejected refresh");
            }
        }
        using var canceled = new CancellationTokenSource();
        int attempts = 0;
        using var denied = new HttpClient(new Handler((_, _) =>
        {
            attempts++;
            canceled.Cancel();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        }));
        await ExpectAsync<OperationCanceledException>(() => new FileLibrary(denied)
            .BrowseAsync(source, ct: canceled.Token, refresh: true), "canceled refresh");
        Ensure(attempts == 1, "do not issue fallback after cancellation");
    }

    private static async Task ManifestDirectoryAsync()
    {
        var source = new LibrarySource { Kind = SourceKind.WebDav, Address = "https://dav.test/", UserName = "guest" };
        var calls = new List<string>();
        using var http = new HttpClient(new Handler((request, _) =>
        {
            string path = request.RequestUri!.AbsolutePath;
            calls.Add(path);
            Ensure(request.Headers.Authorization?.Scheme == "Basic", "manifest uses source authentication");
            return Task.FromResult(path switch
            {
                "/" => XmlResponse("""
                    <multistatus xmlns="DAV:">
                      <response><href>/live.m3u8</href><propstat><prop/></propstat></response>
                      <response><href>/channels.m3u8</href><propstat><prop/></propstat></response>
                    </multistatus>
                    """),
                "/live.m3u8" => Response("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=900000\nvariant.m3u8"),
                "/channels.m3u8" => Response("#EXTM3U\nlive.m3u8\nhttps://tv.test/other.m3u8\nfile:///C:/bad.mp4"),
                _ => throw new InvalidOperationException("Directory browsing fetched a nested stream.")
            });
        }));
        var library = new FileLibrary(http);
        var directory = await library.BrowseAsync(source);
        Ensure(directory.Count == 2 && directory.All(e => e.IsPlaylist && !e.IsPlayable) && calls.SequenceEqual(["/"]),
            "one directory request, no manifest probes");
        var channels = await library.BrowseAsync(source, "/channels.m3u8");
        Ensure(channels.Count == 2 && channels[0].Path == "/live.m3u8" && channels[1].Path == "https://tv.test/other.m3u8",
            "remote channel list and protocol filtering");
        var hls = (await library.BrowseAsync(source, "/live.m3u8")).Single();
        Ensure(hls.IsPlayable && hls.Path == "/live.m3u8" && calls.SequenceEqual(["/", "/channels.m3u8", "/live.m3u8"])
            && (await library.ResolveAsync(source, hls.Path)).Headers.ContainsKey("Authorization"),
            "remote HLS retains one authenticated media item");
    }

    private static async Task PlaylistAsync()
    {
        var source = new LibrarySource { Kind = SourceKind.Playlist, Address = "https://list.test/start.m3u" };
        using var http = new HttpClient(new Handler((request, _) => Task.FromResult(request.RequestUri!.Host == "list.test"
            ? Redirect("https://cdn.test/list/index.m3u")
            : Response("""
                #EXTM3U
                #EXTINF:-1 group-title="新闻, 体育" tvg-logo="https://cdn.test/1.png",频道,高清
                ../stream/1.m3u8?sign=a%2Bb
                #EXTINF:-1,不可信
                file:///C:/private.mp4
                C:\users\evil.mp4
                \\share.invalid\private.mkv
                edl://local.mp4
                data:text/plain,hi
                https://bad@invalid.test/video.mkv
                rtsp://live.test/stream
                """))));
        var library = new FileLibrary(http);
        var rows = await library.BrowseAsync(source);
        Ensure(rows.Count == 2 && rows[0] is
        {
            Title: "频道,高清", Group: "新闻, 体育", Poster: "https://cdn.test/1.png",
            Path: "https://cdn.test/stream/1.m3u8?sign=a%2Bb"
        } && rows[1].Path.StartsWith("rtsp:", StringComparison.Ordinal),
            "M3U filtering, headers and base");
        await ExpectAsync<InvalidDataException>(() => library.ResolveAsync(source, @"C:\private.mp4"), "remote local path");

        using var hls = new HttpClient(new Handler((_, _) => Task.FromResult(Response("""
            #EXTM3U
            #EXT-X-TARGETDURATION:6
            #EXTINF:6,
            part01.ts
            #EXTINF:6,
            part02.ts
            """))));
        var single = (await new FileLibrary(hls).BrowseAsync(source)).Single();
        Ensure(single.IsPlayable && single.Path == source.Address, "preserve HLS");

        var dav = new LibrarySource { Kind = SourceKind.WebDav, Address = "https://dav.test/", UserName = "guest", Secret = "demo" };
        using var redirect = new HttpClient(new Handler((request, _) =>
        {
            if (request.RequestUri!.Host == "dav.test")
            {
                Ensure(request.Headers.Authorization?.Scheme == "Basic", "playlist authorization");
                return Task.FromResult(Redirect("https://cdn.test/m.m3u"));
            }
            Ensure(request.Headers.Authorization == null, "strip credentials on playlist redirect");
            return Task.FromResult(Response("#EXTM3U\n../E%20P.mkv\n../../outside.mkv\nhttps://other.test/media.mp4"));
        }));
        var nested = await new FileLibrary(redirect).BrowseAsync(dav, "/shows/list.m3u");
        Ensure(nested.Count == 2 && nested[0].Path == "/E P.mkv", "gateway playlist root");
    }

    private static async Task ErrorsAsync()
    {
        var dav = new LibrarySource { Kind = SourceKind.WebDav, Address = "https://dav.test/" };
        var api = new LibrarySource { Kind = SourceKind.OpenList, Address = "https://open.test/" };
        using var denied = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized))));
        var error = await ExpectAsync<ServiceException>(() => new FileLibrary(denied).BrowseAsync(dav), "WebDAV 401");
        Ensure(error.Unauthorized, "DAV unauthorized flag");
        using var innerDenied = new HttpClient(new Handler((_, _) => Task.FromResult(XmlResponse("""
            <multistatus xmlns="DAV:"><response><href>/</href><propstat><status>HTTP/1.1 403 Forbidden</status></propstat></response></multistatus>
            """))));
        error = await ExpectAsync<ServiceException>(() => new FileLibrary(innerDenied).BrowseAsync(dav), "WebDAV inner 403");
        Ensure(error.Unauthorized, "DAV multistatus unauthorized flag");
        using var apiDenied = new HttpClient(new Handler((_, _) => Task.FromResult(Response(
            """{"code":403,"message":"raw server details","data":null}"""))));
        error = await ExpectAsync<ServiceException>(() => new FileLibrary(apiDenied).BrowseAsync(api), "OpenList 403");
        Ensure(error.Unauthorized && !error.Message.Contains("raw server details"), "gateway safe error");
        using var untrusted = new HttpClient(new Handler((_, _) => Task.FromResult(Response(
            """{"code":200,"data":{"raw_url":"file:///C:/data.mkv"}}"""))));
        await ExpectAsync<InvalidDataException>(() => new FileLibrary(untrusted).ResolveAsync(api, "/file.mkv"), "gateway bad URL");
        var privateApi = new LibrarySource { Kind = SourceKind.OpenList, Address = api.Address, Secret = "fixture-token" };
        using var exposed = new HttpClient(new Handler((_, _) => Task.FromResult(Response(
            """{"code":200,"data":{"raw_url":"https://cdn.test/file?token=fixture-token"}}"""))));
        await ExpectAsync<InvalidDataException>(() => new FileLibrary(exposed).ResolveAsync(privateApi, "/file.mkv"), "gateway API token");
        using var repeated = new HttpClient(new Handler((_, _) => Task.FromResult(Response(
            """{"code":200,"data":{"content":[{"name":"a.mkv"}],"total":2}}"""))));
        await ExpectAsync<InvalidDataException>(() => new FileLibrary(repeated).BrowseAsync(api), "non-advancing gateway");
        using var malformed = new HttpClient(new Handler((_, _) => Task.FromResult(XmlResponse(
            "<!DOCTYPE d:multistatus [<!ENTITY body 'test'>]><d:multistatus xmlns:d='DAV:'/>"))));
        await ExpectAsync<XmlException>(() => new FileLibrary(malformed).BrowseAsync(dav), "DAV DTD disabled");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await ExpectAsync<OperationCanceledException>(() => new FileLibrary(denied).BrowseAsync(dav, ct: cancelled.Token), "cancellation");
    }

    private static async Task StreamFilesAsync()
    {
        var dav = new LibrarySource { Kind = SourceKind.WebDav, Address = "https://dav.test/dav/", UserName = "试用", Secret = "示例" };
        using var http = new HttpClient(new Handler((request, _) =>
        {
            Ensure(request.Headers.Authorization?.Scheme == "Basic", "STRM require original credentials");
            return Task.FromResult(Response(request.RequestUri!.AbsolutePath switch
            {
                "/dav/direct.strm" => "\uFEFF# comment\r\nhttps://cdn.test/stream.m3u8?sign=x%2By\r\n",
                "/dav/local.strm" => "file:///C:/private.mkv",
                "/dav/plugin.strm" => "plugin://player.test/play",
                "/dav/device.strm" => @"\\host.test\media\movie.mp4",
                _ => "https://cdn.test/s.mkv|header=value"
            }));
        }));
        var library = new FileLibrary(http);
        Ensure(FileLibrary.IsMedia("direct.STRM"), "STRM extension");
        var stream = await library.ResolveAsync(dav, "/direct.strm");
        Ensure(stream.Address == "https://cdn.test/stream.m3u8?sign=x%2By" && stream.Headers.Count == 0,
            "STRM isolate credentials");
        foreach (string bad in new[] { "/local.strm", "/plugin.strm", "/device.strm", "/header.strm" })
            await ExpectAsync<InvalidDataException>(() => library.ResolveAsync(dav, bad), "unsupported STRM target");
    }

    private static async Task SidecarReadsAsync()
    {
        var file = new FileResource("https://example.test/image", new Dictionary<string, string>
        {
            ["Authorization"] = "Bearer example"
        });
        using var http = new HttpClient(new Handler((request, _) =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == "/image")
            {
                Ensure(request.Headers.Authorization != null, "origin carries authorization");
                return Task.FromResult(Redirect("https://assets.test/signed"));
            }
            Ensure(request.Headers.Authorization == null, "cross-origin metadata strips authentication");
            return Task.FromResult(uri.Host == "assets.test" ? Redirect("https://example.test/back") : Response("12345"));
        }));
        var library = new FileLibrary(http);
        Ensure(Encoding.UTF8.GetString(await library.ReadFileAsync(file, 5)) == "12345", "bounded media read");
        await ExpectAsync<InvalidDataException>(() => library.ReadFileAsync(file, 4), "media size bound");
        await ExpectAsync<ArgumentOutOfRangeException>(() => library.ReadFileAsync(file, 0), "invalid size bound");
        using var downgrade = new HttpClient(new Handler((_, _) => Task.FromResult(Redirect("http://assets.test/raw"))));
        await ExpectAsync<InvalidDataException>(() => new FileLibrary(downgrade).ReadFileAsync(file, 1024), "HTTPS downgrade");
        using var credentials = new HttpClient(new Handler((_, _) => Task.FromResult(Redirect("https://assets.test/raw?auth=example"))));
        await ExpectAsync<InvalidDataException>(() => new FileLibrary(credentials).ReadFileAsync(file, 1024), "sidecar authorization in URL");
        using var waiting = new CancellationTokenSource();
        using var slow = new HttpClient(new Handler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return Response("late");
        }));
        var pending = new FileLibrary(slow).ReadFileAsync(file, 256, waiting.Token);
        waiting.Cancel();
        await ExpectAsync<OperationCanceledException>(() => pending, "in-flight cancellation");
    }

    private static HttpResponseMessage Response(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };
    private static HttpResponseMessage XmlResponse(string xml) => new(HttpStatusCode.MultiStatus)
    { Content = new StringContent(xml, Encoding.UTF8, "application/xml") };
    private static HttpResponseMessage Redirect(string target) => new(HttpStatusCode.Redirect)
    { Headers = { Location = new Uri(target) } };

    private static void Ensure(bool ok, string point)
    {
        if (!ok) throw new InvalidOperationException("File library: " + point);
    }

    private static async Task<T> ExpectAsync<T>(Func<Task> action, string point) where T : Exception
    {
        try { await action(); }
        catch (T error) { return error; }
        throw new InvalidOperationException("File library: expected exception at " + point);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }
}
