using System.Net;
using System.Text;
using System.Text.Json;
using LovisPlayer.Core;

namespace LovisPlayer.Tests;

/// <summary>Emby request/response contracts. All payloads and hosts are synthetic and no sockets are opened.</summary>
public static class EmbyTests
{
    private const string Origin = "https://library.test:9443";
    private const string Root = "/tenant/emby/";
    private const string User = "Users/user-42";
    private const string Device = "desk+fixture /中文";
    private const string Token = "fixture-access-only";
    private const string UserName = "森林+影迷 & #2";
    private const string Password = "  fixture-pass \"\\$&+?#%*' \r\n🧪  ";
    private const string Public = "System/Info/Public";
    private const string Login = "Users/AuthenticateByName";
    private const string Info = """{"id":"server-1","ServerName":"合成媒体库","Version":"4.10.0"}""";
    private const string Auth = """
        {"AccessToken":"fixture-access-only","ServerId":"server-1","User":{"Id":"user-42","Name":"影迷"}}
        """;
    private const string Episode = """
        {"Id":"ep7","Type":"Episode","Name":"灯塔","SeriesId":"show1","SeasonId":"season2",
         "SeriesName":"海岸","ParentIndexNumber":2,"IndexNumber":"7","RunTimeTicks":"12000000000",
         "UserData":{"Played":false,"PlaybackPositionTicks":"3000000000","IsFavorite":true},
         "SeriesPrimaryImageTag":"series-poster","ImageTags":{"Primary":"still","Logo":"brand"},
         "BackdropImageTags":["wide-0","wide-1"],"Genres":["剧情","科幻"],"ProductionYear":2024,
         "People":[{"Type":"Director","Name":"导演甲"}],"Overview":"合成剧情",
         "Chapters":[{"MarkerType":"IntroEnd","StartPositionTicks":"620000000","ChapterIndex":3,"ImageTag":"tag-3"}],
         "MediaSources":[{"Id":"v-main","Container":"mkv","MediaStreams":[
            {"Type":"Video","Codec":"hevc","Width":3840,"Height":2160,"BitDepth":10,"ColorTransfer":"smpte2084"}]}]}
        """;
    private const string Page = """{"Items":[""" + Episode + """],"TotalRecordCount":"73"}""";

    public static async Task RunAsync()
    {
        await AuthenticationAsync();
        await LoginFailuresAsync();
        await LibraryAsync();
        await ShowsAsync();
        await ImagesAsync();
        await LogosAsync();
        await ActionsAsync();
        VersionLabels();
        await VersionsAsync();
        await RememberedVersionsAsync();
        await PlaybackFallbacksAsync();
    }

    private static async Task AuthenticationAsync()
    {
        var api = new MockApi();
        using var http = new HttpClient(api);
        api.Expect(HttpMethod.Get, Public, Info, guest: true);
        api.Expect(HttpMethod.Post, Login, Auth, call =>
        {
            Check(call.Query.Count == 0, "login URL must have no arguments");
            Check(call.Body.EnumerateObject().Count() == 2 &&
                call.Body.GetProperty("Username").GetString() == UserName &&
                call.Body.GetProperty("Pw").GetString() == Password, "exact UTF-8 login body including whitespace");
        }, guest: true);
        var server = await EmbyClient.LoginAsync(http,
            " library.test:9443/tenant/emby/web/index.html?old=session#home ", $" {UserName} ", Password, Device);
        Check(server.Kind == SourceKind.Emby && server.Address == Origin + Root &&
            server.Name == "合成媒体库" && server.ServerId == "server-1" &&
            server.UserName == "影迷" && server.UserId == "user-42" && server.Secret == Token,
            "bind canonical server and user identity");
        Check(!JsonSerializer.Serialize(server).Contains("fixture-pass") && !server.SafeAddress.Contains(Token),
            "password absent from saved account and credentials absent from display address");

        var client = new EmbyClient(http, server, Device);
        api.Expect(HttpMethod.Get, Public, Info, guest: true);
        await client.VerifyServerAsync();
        api.Expect(HttpMethod.Get, User + "/Views");
        await client.ViewsAsync();
        api.Expect(HttpMethod.Get, Public, """{"Id":"replacement"}""", guest: true);
        var swapped = await ThrowsAsync<ServiceException>(() => client.VerifyServerAsync());
        Check(swapped.Unauthorized, "server replacement invalidates the stored identity before private requests");

        // Some reverse proxies append /emby on their own. Only a 404 probes the shorter base.
        api.Expect(HttpMethod.Get, Public, status: HttpStatusCode.NotFound, guest: true);
        api.Expect(HttpMethod.Get, "/tenant/" + Public, """{"Id":"server-2","ServerName":" "}""", guest: true);
        api.Expect(HttpMethod.Post, "/tenant/" + Login,
            """{"AccessToken":"second-fixture","User":{"Id":"user-2"}}""", call =>
            {
                Check(call.Body.GetProperty("Pw").GetString() == "", "blank passwords stay blank");
            }, guest: true);
        var proxy = await EmbyClient.LoginAsync(http, Origin + "/tenant/web", UserName, "", Device);
        Check(proxy.Address == Origin + "/tenant/" && proxy.Name == "library.test" &&
            proxy.UserName == UserName && proxy.ServerId == "server-2", "proxy root and missing names");
        Check(http.DefaultRequestHeaders.Authorization == null && !http.DefaultRequestHeaders.Contains("X-Emby-Token"),
            "no credentials on the shared HttpClient");
        api.Done();
    }

    private static async Task LoginFailuresAsync()
    {
        var api = new MockApi();
        using var http = new HttpClient(api);
        Task<LibrarySource> SignIn() => EmbyClient.LoginAsync(http, Origin + Root, UserName, Password, Device);
        await ThrowsAsync<ArgumentException>(() => EmbyClient.LoginAsync(http, Origin + Root, "  ", Password, Device));
        foreach (string invalid in new[] { "ftp://library.test", "https://a:b@library.test", " " })
            await ThrowsAsync<ArgumentException>(() => EmbyClient.LoginAsync(http, invalid, UserName, Password, Device));

        foreach (var invalid in new[]
        {
            new LibrarySource { Address = Origin + Root, Kind = SourceKind.WebDav, UserId = "a", Secret = Token },
            new LibrarySource { Address = Origin + Root, Kind = SourceKind.Emby, UserId = "a" },
            new LibrarySource { Address = Origin + Root, Kind = SourceKind.Emby, Secret = Token },
            new LibrarySource { Address = "https://name@library.test/", Kind = SourceKind.Emby, UserId = "a", Secret = Token }
        })
        {
            await ThrowsAsync<ArgumentException>(() => Task.FromResult(new EmbyClient(http, invalid, Device)));
        }

        foreach (var malformed in new[] { "{}", """{"Id":"  "}""", """{"Id":null}""" })
        {
            api.Expect(HttpMethod.Get, Public, malformed, guest: true);
            await ThrowsAsync<ServiceException>(SignIn);
        }
        api.Expect(HttpMethod.Get, Public, status: HttpStatusCode.TooManyRequests, guest: true);
        var rateLimited = await ThrowsAsync<ServiceException>(SignIn);
        Check(rateLimited.Status == HttpStatusCode.TooManyRequests && !rateLimited.Unauthorized,
            "rate limits do not trigger a second login attempt or invalidate credentials");
        api.Expect(HttpMethod.Get, Public, status: HttpStatusCode.Redirect, guest: true);
        var redirect = await ThrowsAsync<ServiceException>(SignIn);
        Check(redirect.Status == HttpStatusCode.Redirect, "do not post a password after an unexpected redirect");
        foreach (string response in new[]
        {
            """{"User":{"Id":"id"}}""",
            """{"AccessToken":"t","User":{"Id":" "}}""",
            """{"AccessToken":"t","User":{"Id":"id"},"ServerId":"server-2"}""",
            "null"
        })
        {
            api.Expect(HttpMethod.Get, Public, Info, guest: true);
            api.Expect(HttpMethod.Post, Login, response, guest: true);
            await ThrowsAsync<ServiceException>(SignIn);
        }
        foreach (var (reason, hint, status) in new[]
        {
            ("User is locked", "锁定", HttpStatusCode.Forbidden),
            ("Account disabled", "停用", HttpStatusCode.Forbidden),
            ("Client restricted", "客户端", HttpStatusCode.Forbidden),
            ("Client is blocked by administrator", "客户端", HttpStatusCode.Forbidden),
            ("Device is blocked", "设备", HttpStatusCode.Forbidden),
            ("Device limit", "设备", HttpStatusCode.Forbidden),
            ("Invalid password", "密码", HttpStatusCode.Unauthorized),
            ("Unknown", "拒绝登录", HttpStatusCode.Unauthorized)
        })
        {
            api.Expect(HttpMethod.Get, Public, Info, guest: true);
            api.Expect(HttpMethod.Post, Login, $"{reason}: {Password} {Token}", status: status, guest: true);
            var failure = await ThrowsAsync<ServiceException>(SignIn);
            Check(failure.Status == status && failure.Unauthorized && failure.Message.Contains(hint) &&
                !failure.Message.Contains("fixture-pass") && !failure.Message.Contains(Token),
                "localized login failure without echoing a private response");
        }
        api.Done();
    }

    private static async Task LibraryAsync()
    {
        var api = new MockApi();
        using var http = new HttpClient(api);
        var client = Client(http);
        api.Expect(HttpMethod.Get, User + "/Views", """
            {"Items":[{"Id":"films","CollectionType":"movies"},{"Id":"shows","CollectionType":"tvshows"},
             {"Id":"mixed"},{"Id":"ignore1","CollectionType":"books"},{"Id":"ignore2","CollectionType":"photos"},
             {"Id":"ignore3","CollectionType":"music"},{"Id":"ignore4","CollectionType":"games"}]}
            """, call => call.Has("IncludeExternalContent", "false"));
        var views = await client.ViewsAsync();
        Check(views.Select(i => i.Id).SequenceEqual(["films", "shows", "mixed"]), "video-only views and mixed folders");

        const string term = "海岸 + A&B #2? / 5% = 北";
        api.Expect(HttpMethod.Get, User + "/Items", Page, call =>
        {
            call.Has("ParentId", "folder+/A");
            call.Has("SearchTerm", term);
            call.Has("Filters", "IsFavorite,IsUnplayed");
            call.Has("Genres", "科幻 & 奇幻");
            call.Has("Years", "2024");
            call.Has("Recursive", "true");
            call.Has("IncludeItemTypes", "Movie,Series");
            call.Has("StartIndex", "48");
            call.Has("Limit", "24");
            call.Has("SortBy", "CommunityRating,SortName");
            call.Has("SortOrder", "Ascending");
            call.Has("EnableTotalRecordCount", "true");
            call.Has("EnableImageTypes", "Primary,Backdrop,Thumb,Logo");
            call.Has("ImageTypeLimit", "1");
            call.Includes("Fields", "Overview", "Genres", "MediaStreams");
        });
        var results = await client.ItemsAsync(new LibraryQuery(Parent: "folder+/A", Search: $"  {term}  ",
            Types: "Movie,Series", Filter: "IsFavorite,IsUnplayed", Sort: "CommunityRating",
            Ascending: true, Start: 48, Limit: 24, Genre: "科幻 & 奇幻", Year: 2024));
        Check(results.TotalRecordCount == 73 && results.Items.Single().Id == "ep7", "search result count and page data");

        api.Expect(HttpMethod.Get, User + "/Items", inspect: call =>
        {
            call.Has("StartIndex", "0");
            call.Has("Limit", "150");
            call.Has("SortOrder", "Descending");
            call.Has("SortBy", "DateCreated,SortName");
            call.Includes("IncludeItemTypes", "Movie", "Series", "BoxSet", "Video");
            call.Omits("ParentId", "SearchTerm", "Genres", "Filters", "Years");
        });
        await client.ItemsAsync(new LibraryQuery(Search: " ", Start: -1, Limit: 999));
        api.Expect(HttpMethod.Get, User + "/Items", inspect: call =>
        {
            call.Has("Limit", "1");
            call.Has("Recursive", "false");
            call.Has("SortBy", "SortName");
            call.Omits("IncludeItemTypes");
        });
        await client.ItemsAsync(new LibraryQuery(Recursive: false, Sort: "SortName", Limit: 0));
        api.Expect(HttpMethod.Get, User + "/Items/Resume", Page, call =>
        {
            call.Has("MediaTypes", "Video");
            call.Has("Recursive", "true");
            call.Has("Limit", "16");
        });
        var episode = (await client.ResumeAsync()).Items.Single();
        Check(episode.Seconds == 1200 && episode.Resume == 300 && episode.Percent == 25,
            "64-bit string ticks and resume progress");
        episode.UserData!.Played = true;
        Check(episode.Resume == 0 && episode.Percent == 0, "completed item must not auto-resume");
        api.Done();
    }

    private static async Task ShowsAsync()
    {
        var api = new MockApi();
        using var http = new HttpClient(api);
        var client = Client(http);
        api.Expect(HttpMethod.Get, "Shows/NextUp", Page, call =>
        {
            call.Has("UserId", "user-42");
            call.Omits("SeriesId");
        });
        Check((await client.NextUpAsync(null)).Items.Count == 1, "global next up");
        api.Expect(HttpMethod.Get, "Shows/NextUp", Page, call => call.Has("SeriesId", "show+1"));
        await client.NextUpAsync("show+1");

        api.Expect(HttpMethod.Get, "Shows/show%2B1/Seasons",
            """{"Items":[{"Id":"season2","Type":"Season","IndexNumber":2}]}""", call =>
            {
                call.Has("UserId", "user-42");
                call.Has("IsMissing", "false");
            });
        Check((await client.SeasonsAsync("show+1")).Items.Single().IndexNumber == 2, "season number");
        foreach (var season in new string?[] { "season & 2", null })
        {
            api.Expect(HttpMethod.Get, "Shows/show%2B1/Episodes", Page, call =>
            {
                call.Has("UserId", "user-42");
                call.Has("IsMissing", "false");
                if (season == null) call.Omits("SeasonId");
                else call.Has("SeasonId", season);
            });
            var episode = (await client.EpisodesAsync("show+1", season)).Items.Single();
            Check(episode.IsVideo && episode.IsEpisode && episode.EpisodeNumber == "S02E07" &&
                episode.Title == "海岸" && episode.FullTitle.Contains("灯塔"), "episode titles and numbering");
        }

        api.Expect(HttpMethod.Get, User + "/Items/ep7", Episode, call =>
            call.Includes("Fields", "Chapters", "People", "MediaSources", "ProviderIds", "Studios"));
        var item = await client.ItemAsync("ep7");
        Check(item.Chapters?.Single() is { Seconds: 62, ChapterIndex: 3, ImageTag: "tag-3" } && item.People?.Single().Name == "导演甲" &&
            item.Video is { Hdr: "HDR", Resolution: "4K", BitDepth: 10 } &&
            item.UserData?.IsFavorite == true && item.Year == "2024", "detail fields and source-level HDR metadata");
        api.Expect(HttpMethod.Get, "Items/ep7/Similar", Page, call =>
        {
            call.Has("UserId", "user-42");
            call.Has("Limit", "12");
        });
        await client.SimilarAsync("ep7");
        api.Done();
    }

    private static async Task ImagesAsync()
    {
        var episode = JsonSerializer.Deserialize<MediaItem>(Episode,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Check(EmbyClient.Artwork(episode, ArtworkType.Poster, 300) == new ArtReference("show1", "Primary", "series-poster", 300),
            "episodes use the series poster in the wall");
        Check(EmbyClient.Artwork(episode, ArtworkType.Thumb, 512) == new ArtReference("ep7", "Primary", "still", 512),
            "episode thumb falls back to its still");
        Check(EmbyClient.Artwork(episode, ArtworkType.Backdrop, 1920) == new ArtReference("ep7", "Backdrop", "wide-0", 1920),
            "first own backdrop");
        var camel = new MediaItem
        {
            Id = "ep8",
            Type = "Episode",
            SeriesId = "series",
            SeriesPrimaryImageTag = " ",
            ImageTags = new() { ["primary"] = "still8", ["thumb"] = "  ", ["logo"] = "art" },
            BackdropImageTags = ["wide"]
        };
        Check(EmbyClient.Artwork(camel, ArtworkType.Thumb, 512) == new ArtReference("ep8", "Primary", "still8", 512) &&
            EmbyClient.Artwork(camel, ArtworkType.Poster, 300) == new ArtReference("ep8", "Primary", "still8", 300) &&
            EmbyClient.Logo(camel, 480) == new ArtReference("ep8", "Logo", "art", 480),
            "camel-cased image tags still select the episode still over its backdrop and ignore blank revisions");
        camel.ImageTags["thumb"] = "wide8";
        Check(EmbyClient.Artwork(camel, ArtworkType.Thumb, 512) == new ArtReference("ep8", "Thumb", "wide8", 512),
            "prefer a valid camel-cased thumbnail");
        var movie = new MediaItem
        {
            Id = "film",
            ImageTags = new() { ["Primary"] = "portrait", ["Thumb"] = "landscape" },
            BackdropImageTags = ["backdrop"]
        };
        Check(EmbyClient.Artwork(movie, ArtworkType.Thumb, 512) == new ArtReference("film", "Thumb", "landscape", 512) &&
            EmbyClient.Artwork(movie, ArtworkType.Poster, 300) == new ArtReference("film", "Primary", "portrait", 300),
            "prefer the requested aspect when both primary and thumbnail exist");
        var parent = new MediaItem { ParentBackdropItemId = "root", ParentBackdropImageTags = ["inherited"] };
        Check(EmbyClient.Artwork(parent, ArtworkType.Thumb, 360) == new ArtReference("root", "Backdrop", "inherited", 360) &&
            EmbyClient.Artwork(parent, ArtworkType.Logo, 160) == null &&
            EmbyClient.Artwork(new MediaItem(), ArtworkType.Poster, 100) == null, "safe missing artwork");

        var api = new MockApi();
        using var http = new HttpClient(api);
        var client = Client(http);
        byte[] payload = [137, 80, 78, 71, 0, 255, 1];
        api.Expect(HttpMethod.Get, "Items/ep7/Images/Logo/0", inspect: call =>
        {
            call.Has("MaxWidth", "64");
            call.Has("Format", "Png");
            call.Has("Tag", "brand");
        }, content: new ByteArrayContent(payload));
        var logo = EmbyClient.Artwork(episode, ArtworkType.Logo, 12)!;
        Check((await client.ImageAsync(logo)).SequenceEqual(payload), "binary image data");
        api.Expect(HttpMethod.Get, "Items/ep7/Images/Chapter/3", inspect: call =>
        {
            call.Has("MaxWidth", "384");
            call.Has("Tag", "tag-3");
        }, content: new ByteArrayContent(payload));
        await client.ImageAsync(new("ep7", "Chapter", "tag-3", 384, 3));
        await ThrowsAsync<ArgumentOutOfRangeException>(() => client.ImageAsync(new("ep7", "Chapter", "bad", 384, -1)));
        api.Expect(HttpMethod.Get, "Items/a%2Fb/Images/Primary/0", inspect: call =>
        {
            call.Has("MaxWidth", "3840");
            call.Has("Format", "Jpg");
            call.Has("Quality", "88");
            call.Has("Tag", "a+/=&版本");
        }, content: new ByteArrayContent(payload));
        await client.ImageAsync(new ArtReference("a/b", "Primary", "a+/=&版本", 8000));
        api.Expect(HttpMethod.Get, "Items/empty/Images/Primary/0", inspect: call => call.Omits("Tag"),
            status: HttpStatusCode.NotFound);
        var missing = await ThrowsAsync<ServiceException>(() => client.ImageAsync(new("empty", "Primary", null, 320)));
        Check(missing.Status == HttpStatusCode.NotFound, "missing image status");

        // Deliberately advertise a large resource without allocating it in the test process.
        var oversized = new ByteArrayContent([1]);
        oversized.Headers.ContentLength = 13 * 1024 * 1024;
        api.Expect(HttpMethod.Get, "Items/large/Images/Primary/0", content: oversized);
        await ThrowsAsync<HttpRequestException>(() => client.ImageAsync(new("large", "Primary", null, 320)));
        api.Done();
    }

    private static async Task LogosAsync()
    {
        var api = new MockApi();
        using var http = new HttpClient(api);
        var client = Client(http);
        api.Expect(HttpMethod.Get, User + "/Items", """
            {"Items":[
              {"Id":"film","Type":"Movie","ImageTags":{"Logo":"film-title"},
               "ParentLogoItemId":"collection","ParentLogoImageTag":"collection-title"},
              {"Id":"show+1","Type":"Series","ImageTags":{"logo":"title+/=&版本"}},
              {"Id":"s2","Type":"Season","SeriesId":"show+1","ParentLogoImageTag":"title+/=&版本"}
            ]}
            """, call => call.Includes("EnableImageTypes", "Logo"));
        var wall = (await client.ItemsAsync(new LibraryQuery())).Items;
        Check(EmbyClient.Artwork(wall[0], ArtworkType.Logo, 640) == new ArtReference("film", "Logo", "film-title", 640),
            "own title art wins over collection art");
        var series = wall[1];
        var expected = new ArtReference("show+1", "Logo", "title+/=&版本", 640);
        Check(EmbyClient.Logo(series, 640) == expected && EmbyClient.Logo(wall[2], 640) == expected,
            "a season can use a parent logo revision with an explicit series id");

        api.Expect(HttpMethod.Get, "Shows/show%2B1/Episodes", """
            {"Items":[
              {"Id":"ep1","Type":"Episode","SeriesId":"show+1","ImageTags":{"Logo":" "},
               "ParentLogoItemId":"show+1","ParentLogoImageTag":"title+/=&版本"},
              {"Id":"ep2","Type":"Episode","SeriesId":"show+1","SeriesPrimaryImageTag":"poster",
               "ParentLogoItemId":"show+1","ParentLogoImageTag":"","BackdropImageTags":["still"]},
              {"Id":"ep3","Type":"Episode","SeriesId":"show+1","ParentLogoItemId":"s2","ParentLogoImageTag":"special"}
            ]}
            """);
        var episodes = (await client.EpisodesAsync("show+1", "s2")).Items;
        var inherited = EmbyClient.Artwork(episodes[0], ArtworkType.Logo, 640);
        Check(inherited == expected && EmbyClient.Logo(episodes[1], 640, series) == expected,
            "series, season and episodes share the owner, revision and width used by the artwork cache");
        Check(EmbyClient.Logo(episodes[2], 640, series) == new ArtReference("s2", "Logo", "special", 640),
            "an explicit parent art owner takes priority over the series");
        Check(EmbyClient.Artwork(episodes[1], ArtworkType.Logo, 640) == null &&
            EmbyClient.Logo(new MediaItem { Type = "Season", SeriesId = "other" }, 640, series) == null &&
            EmbyClient.Logo(new MediaItem { Type = "Movie", SeriesId = series.Id }, 640, series) == null &&
            EmbyClient.Logo(new MediaItem { ParentLogoImageTag = "orphan" }, 640) == null &&
            EmbyClient.Logo(new MediaItem { ParentLogoItemId = "..", ParentLogoImageTag = "tag" }, 640) == null,
            "no probing missing logos or borrowing an unrelated image");

        var saved = new EmbyClient(http, client.Server, Device, verifySavedSession: true);
        api.Expect(HttpMethod.Get, Public, Info, guest: true);
        byte[] payload = [137, 80, 78, 71, 0, 255, 1];
        api.Expect(HttpMethod.Get, "Items/show%2B1/Images/Logo/0", inspect: call =>
        {
            call.Has("MaxWidth", "640");
            call.Has("Tag", expected.Tag!);
            call.Has("Format", "Png");
            call.Omits("api_key");
        }, content: new ByteArrayContent(payload));
        Check((await saved.ImageAsync(inherited!)).SequenceEqual(payload), "authenticated inherited PNG request");

        api.Expect(HttpMethod.Get, User + "/Items/ep1", """
            {"Id":"ep1","Type":"Episode","ParentLogoItemId":"show+1","ParentLogoImageTag":"new"}
            """);
        var updated = EmbyClient.Logo(await saved.ItemAsync("ep1"), 640);
        Check(updated == (expected with { Tag = "new" }), "a refreshed parent tag invalidates the old cache key");
        api.Expect(HttpMethod.Get, "Items/show%2B1/Images/Logo/0", inspect: call => call.Has("Tag", "new"),
            status: HttpStatusCode.NotFound);
        var missing = await ThrowsAsync<ServiceException>(() => saved.ImageAsync(updated!));
        Check(missing.Status == HttpStatusCode.NotFound, "deleted logo remains a missing image for title fallback");

        var replaced = new EmbyClient(http, client.Server, Device, verifySavedSession: true);
        api.Expect(HttpMethod.Get, Public, """{"Id":"replacement-server"}""", guest: true);
        Check((await ThrowsAsync<ServiceException>(() => replaced.ImageAsync(inherited!))).Unauthorized,
            "cached logo references do not send an account token to a replacement server");
        api.Done();
    }

    private static async Task ActionsAsync()
    {
        var api = new MockApi();
        using var http = new HttpClient(api);
        var client = Client(http);
        foreach (var enabled in new[] { true, false })
        {
            var method = enabled ? HttpMethod.Post : HttpMethod.Delete;
            api.Expect(method, User + "/FavoriteItems/ep%2B7", status: HttpStatusCode.NoContent);
            await client.SetFavoriteAsync("ep+7", enabled);
            api.Expect(method, User + "/PlayedItems/ep%2B7", status: HttpStatusCode.NoContent);
            await client.SetPlayedAsync("ep+7", enabled);
            api.Expect(method, User + "/PlayedItems/season%2B7", enabled
                ? """{"ItemId":"season+7","Played":true}""" : """{"itemId":"season+7","played":false}""");
            await client.SetPlayedAsync("season+7", enabled);
        }
        api.Expect(HttpMethod.Delete, User + "/PlayedItems/season%2B7", """{"Played":true}""");
        await ThrowsAsync<ServiceException>(() => client.SetPlayedAsync("season+7", false));
        api.Expect(HttpMethod.Post, User + "/PlayedItems/season%2B7", """{"ItemId":"another","Played":true}""");
        await ThrowsAsync<ServiceException>(() => client.SetPlayedAsync("season+7", true));
        api.Expect(HttpMethod.Post, User + "/PlayedItems/season%2B7", status: HttpStatusCode.Forbidden);
        var refused = await ThrowsAsync<ServiceException>(() => client.SetPlayedAsync("season+7", true));
        Check(refused.Status == HttpStatusCode.Forbidden, "a denied season edit never fans out into child writes");
        await ThrowsAsync<OperationCanceledException>(() => client.ItemsAsync(new LibraryQuery(), new CancellationToken(true)));
        api.Expect(HttpMethod.Get, User + "/Views", status: HttpStatusCode.Unauthorized);
        Check((await ThrowsAsync<ServiceException>(() => client.ViewsAsync())).Unauthorized, "expired session");
        api.Expect(HttpMethod.Post, "Sessions/Logout", status: HttpStatusCode.NoContent);
        await client.LogoutAsync();
        api.Done();

        var other = new LibrarySource { Kind = SourceKind.Emby, Address = "https://second.test/emby/" };
        var settings = new PlayerSettings
        {
            ActiveSourceId = client.Server.Key,
            Sources = [client.Server, other],
            History = [new() { SourceId = other.Key }, new() { SourceId = client.Server.Key }],
            SkipRules = { [client.Server.Key + "/series/1"] = new SkipRule(90, 0), [other.Key + "/series/1"] = new SkipRule(60, 0) }
        };
        settings.Forget(client.Server);
        Check(settings.ActiveSource == other && settings.Sources.Count == 1 && settings.History.Single().SourceId == other.Key &&
            settings.SkipRules.Single().Value.IntroSeconds == 60, "forget only this server's state");
    }

    private static void VersionLabels()
    {
        var first = new MediaSource { Id = "one", Name = "导演剪辑版", Bitrate = 18_000_000 };
        var alternate = new MediaSource
        {
            Id = "two",
            Container = "mp4",
            MediaStreams =
            [
                new() { Type = "Video", IsExternal = true, Width = 3840, VideoRange = "HDR", Bitrate = 8_000_000 },
                new() { Type = "Video", Width = 1920, VideoRange = "sdr", Bitrate = 900_000 }
            ]
        };
        var missing = new MediaSource { Id = "other", Name = "https://private.invalid/secret" };
        var item = new MediaItem
        {
            MediaSources = [first, alternate, missing],
            Container = "mkv",
            Size = 4L << 30,
            MediaStreams = [new() { Type = "Video", Width = 3840, ExtendedVideoType = "DoVi", ColorTransfer = "pq" }]
        };
        var original = MediaVersions.Describe(item, first);
        Check(original.Quality == Format.Join("4K", "18 Mbps", "Dolby Vision") &&
            original.Label.EndsWith(Format.Join(first.Name, "MKV", "4 GB"), StringComparison.Ordinal),
            "a version identifies quality before source name, container and file size");
        Check(MediaVersions.Describe(item, alternate) is
        { Resolution: "1080P", Bitrate: "约 900 kbps", Range: "SDR", Size: "", Container: "MP4" } &&
            alternate.Label == Format.Join("1080P", "约 900 kbps", "SDR", "MP4"),
            "alternate source own range and estimated video bitrate, external video ignored");
        Check(MediaVersions.Describe(item, missing) is { Quality: "", Label: "画质未知" } &&
            MediaVersions.Describe(new() { MediaSources = [new(), missing], MediaStreams = item.MediaStreams }, missing)
                is { Resolution: "", Range: "" }, "a sparse source cannot inherit a different file or expose a URL");
        Check(new MediaTrack { BitDepth = 10, Codec = "hevc" }.DynamicRange == "" &&
            new MediaTrack { ExtendedVideoType = "SDR" }.DynamicRange == "SDR" &&
            new MediaTrack { ExtendedVideoType = "HDR" }.DynamicRange == "HDR" &&
            new MediaTrack { VideoRange = "Dolby Vision" }.DynamicRange == "Dolby Vision" &&
            new MediaTrack { ExtendedVideoType = "Hdr10Plus", ColorTransfer = "pq" }.DynamicRange == "HDR10+" &&
            new MediaTrack { VideoRange = "HDR", ColorTransfer = "arib-std-b67" }.DynamicRange == "HLG" &&
            new MediaTrack { ColorTransfer = "smpte2084" }.DynamicRange == "HDR",
            "explicit range metadata, HDR variants and unknown transfer characteristics");
    }

    private static async Task VersionsAsync()
    {
        var api = new MockApi();
        using var http = new HttpClient(api);
        var client = Client(http);
        const string info = """
            {"PlaySessionId":"session-1","ErrorCode":"None","MediaSources":[
              {"Id":"v-main","SupportsDirectPlay":false,"SupportsDirectStream":true,
               "DirectStreamUrl":"/emby/Videos/ep7/first.mp4"},
              {"Id":"v+4K","SupportsDirectPlay":true,"SupportsDirectStream":false,
               "DirectStreamUrl":"/Videos/ep7/direct.mkv?version=4K","MediaStreams":[
                {"Type":"Audio","IsExternal":true,"Codec":"srt","Index":1},
                {"Type":"Subtitle","IsExternal":false,"Codec":"srt","Index":2},
                {"Type":"Subtitle","IsExternal":true,"Codec":"SUBRIP","Language":"zho","Index":3,
                 "DisplayTitle":"简体中文","IsDefault":true},
                {"Type":"Subtitle","IsExternal":true,"Codec":"ssa","Index":4},
                {"Type":"Subtitle","IsExternal":true,"Codec":"WEBVTT","Language":"eng","Index":5,
                 "DeliveryUrl":"/tenant/emby/Videos/ep7/captions.vtt?lang=en"},
                {"Type":"Subtitle","IsExternal":true,"Codec":"pgssub","Index":6}]}
            ]}
            """;
        var item = new MediaItem { Id = "ep7" };
        api.Expect(HttpMethod.Post, "Items/ep7/PlaybackInfo", info, call =>
        {
            call.Has("UserId", "user-42");
            var body = call.Body;
            Check(!body.TryGetProperty("MediaSourceId", out _) && body.GetProperty("UserId").GetString() == "user-42" &&
                body.GetProperty("IsPlayback").GetBoolean() && body.GetProperty("EnableDirectPlay").GetBoolean() &&
                body.GetProperty("EnableDirectStream").GetBoolean() && body.GetProperty("EnableTranscoding").GetBoolean(),
                "negotiate direct playback and HLS fallback without forcing a version");
            var profile = body.GetProperty("DeviceProfile");
            Check(profile.GetProperty("DirectPlayProfiles")[0].GetProperty("Type").GetString() == "Video" &&
                profile.GetProperty("TranscodingProfiles")[0].GetProperty("Protocol").GetString() == "hls" &&
                profile.GetProperty("SubtitleProfiles").EnumerateArray().Any(s =>
                    s.GetProperty("Format").GetString() == "ass" && s.GetProperty("Method").GetString() == "External"),
                "video and external subtitle device profile");
        });
        var first = await client.PrepareAsync(item);
        Check(first.Source.Id == "v-main" && !first.Transcoding &&
            first.Media.Address.AbsolutePath == Root + "Videos/ep7/first.mp4", "first playable version and proxy prefix");

        api.Expect(HttpMethod.Post, "Items/ep7/PlaybackInfo", info, call =>
            Check(call.Body.GetProperty("MediaSourceId").GetString() == "v+4K", "request selected version"));
        var selected = await client.PrepareAsync(item, "v+4K");
        var embedded = client.SubtitleStream(selected, 7);
        Check(embedded.Address.AbsolutePath == Root + "Videos/ep7/v%2B4K/Subtitles/7/Stream.srt" &&
            embedded.Headers.ContainsKey("X-Emby-Token"), "translation must extract from the selected version using Emby headers");
        Check(selected is { ItemId: "ep7", SessionId: "session-1", Transcoding: false, Source.Id: "v+4K" } &&
            selected.Media.Address.PathAndQuery == Root + "Videos/ep7/direct.mkv?version=4K", "selected direct version");
        Check(selected.Subtitles.Count == 3 && selected.Subtitles[0] is
        { Index: 3, Label: "简体中文", Default: true, Extension: "srt", Language: "zho" } &&
            selected.Subtitles[0].Media.Address.AbsolutePath == Root + "Videos/ep7/v%2B4K/Subtitles/3/Stream.srt" &&
            selected.Subtitles[1] is { Extension: "ass", Language: "und", Index: 4 } &&
            selected.Subtitles[2] is { Extension: "vtt", Label: "eng", Index: 5 } &&
            selected.Subtitles[2].Media.Address.PathAndQuery == Root + "Videos/ep7/captions.vtt?lang=en",
            "source-specific external text tracks, codec aliases, language fallback and stream indices");
        api.Expect(HttpMethod.Post, "Items/ep7/PlaybackInfo", info);
        await ThrowsAsync<ServiceException>(() => client.PrepareAsync(item, "removed-version"));

        var fast = new MediaSource { Id = "v+4K", Bitrate = 18_000_000 };
        var small = new MediaSource { Id = "v-main", Bitrate = 6_000_000 };
        var unknown = new MediaSource { Id = "missing" };
        var stale = new MediaSource { Id = "later-removed", Bitrate = 42_000_000 };
        var editions = new MediaItem { Id = "ep7", MediaSources = [unknown, small, fast] };
        const MediaVersionPreference high = MediaVersionPreference.HighestBitrate;
        const MediaVersionPreference low = MediaVersionPreference.LowestBitrate;
        Check(MediaVersions.Preferred([null, unknown, fast, small], low, 0) == small &&
            MediaVersions.Preferred([small, null, unknown, fast], high, 0) == fast &&
            MediaVersions.Preferred([fast, small], MediaVersionPreference.ServerOrder, 0) == null &&
            MediaVersions.Preferred([unknown, new() { Id = "zero", Bitrate = 0 }], low, 0) == null,
            "bitrate order, server default, unknown and zero rates");
        var estimate = new MediaSource { Id = "estimate", Size = 25_000_000, RunTimeTicks = TimeSpan.FromSeconds(10).Ticks };
        var videoOnly = new MediaSource
        {
            Id = "video",
            MediaStreams = [new() { Type = "Audio", Bitrate = 128000 },
            new() { Type = "Video", Bitrate = 5_000_000 }]
        };
        Check(MediaVersions.Preferred([fast, estimate, small], high, 1200) == estimate &&
            MediaVersions.Label(estimate, 1200).Contains("20 Mbps") &&
            MediaVersions.Preferred([videoOnly, small], low, 0) == videoOnly &&
            MediaVersions.Preferred([fast, new() { Id = "tie", Bitrate = 18_000_000 }], high, 0) == fast,
            "version duration, stream fallback and stable bitrate ties");

        var measured = info.Replace("\"v-main\"", "\"v-main\",\"BitRate\":6000000")
            .Replace("\"v+4K\"", "\"v+4K\",\"Bitrate\":18000000");
        async Task ExpectPreference(MediaItem media, string? manual, MediaVersionPreference order,
            string? requested, string result)
        {
            api.Expect(HttpMethod.Post, "Items/ep7/PlaybackInfo", measured, call =>
                Check((call.Body.TryGetProperty("MediaSourceId", out var id) ? id.GetString() : null) == requested,
                    "request only the explicit choice or a known preference"));
            var ticket = await client.PrepareAsync(media, manual, order, CancellationToken.None);
            Check(ticket.Source.Id == result && ticket.Media.Address.AbsolutePath.EndsWith(
                result == fast.Id ? "direct.mkv" : "first.mp4", StringComparison.Ordinal),
                "playback uses the selected source and its own URL");
        }
        await ExpectPreference(editions, null, high, fast.Id, fast.Id);
        await ExpectPreference(editions, null, low, small.Id, small.Id);
        await ExpectPreference(editions, small.Id, high, small.Id, small.Id);
        await ExpectPreference(item, null, high, null, fast.Id);
        var outdated = new MediaItem { Id = "ep7", MediaSources = [small, stale] };
        await ExpectPreference(outdated, null, high, stale.Id, fast.Id);
        const string route = "Items/ep7/PlaybackInfo";
        foreach (string reply in new[]
        {
            """{"MediaSources":[]}""",
            """{"ErrorCode":"NoCompatibleStream"}""",
            """{"MediaSources":[{"Id":"later-removed","SupportsDirectPlay":false,"SupportsDirectStream":false}]}"""
        })
        {
            api.Expect(HttpMethod.Post, route, reply, call =>
                Check(call.Body.GetProperty("MediaSourceId").GetString() == stale.Id, "initially request the known high rate"));
            await ExpectPreference(outdated, null, high, null, fast.Id);
        }
        api.Expect(HttpMethod.Post, route, status: HttpStatusCode.NotFound);
        await ExpectPreference(outdated, null, high, null, fast.Id);
        api.Expect(HttpMethod.Post, route, status: HttpStatusCode.Forbidden);
        await ThrowsAsync<ServiceException>(() => client.PrepareAsync(outdated, null, high, default));
        api.Expect(HttpMethod.Post, route, """{"MediaSources":[]}""");
        await ThrowsAsync<ServiceException>(() => client.PrepareAsync(outdated, stale.Id, low, default));
        api.Expect(HttpMethod.Post, route, """
            {"MediaSources":[null,{"Id":"disc","Container":"iso","Bitrate":90000000},
                {"Id":"denied","SupportsDirectPlay":false,"SupportsDirectStream":false},{"Id":"plain"}]}
            """);
        var usable = await client.PrepareAsync(item, null, high, default);
        Check(usable.Source.Id == "plain", "when bitrates are absent, use the first playable stream");
        api.Done();
    }

    private static async Task RememberedVersionsAsync()
    {
        var server = new LibrarySource { Key = "library" };
        var other = new LibrarySource { Key = "library-2" };
        var settings = JsonSerializer.Deserialize<PlayerSettings>("{}")!;
        Check(settings.VersionChoices.Count == 0, "old profiles have no automatic version overrides");
        settings.VersionPreference = MediaVersionPreference.HighestBitrate;
        static MediaSource Version(string id, string name, int rate, int width = 1920) => new()
        {
            Id = id, Name = name, Bitrate = rate, Container = "mkv",
            MediaStreams = [new() { Type = "Video", Codec = "hevc", Width = width, VideoRange = "SDR" }]
        };
        var movie = new MediaItem { Type = "Movie", Id = "series" };
        var first = new MediaItem { Type = "Episode", SeriesId = "series", Id = "ep6" };
        var fast = Version("4k", "4K", 25_000_000, 3840);
        var small = Version("new-id", "S02E07", 6_100_000);
        var next = new MediaItem { Type = "Episode", SeriesId = "series", Id = "ep7", MediaSources = [fast, small] };
        var replacement = Version("third", "S02E07 alternate", 10_000_000);
        settings.RememberVersion(server, first, Version("old-id", "S01E06", 6_000_000));
        settings.RememberVersion(server, movie, Version("https://example.invalid/token", "private-token", 6_000_000));
        settings.RememberVersion(other, movie, fast);
        string json = JsonSerializer.Serialize(settings);
        Check(!json.Contains("private-token") && !json.Contains("example.invalid"), "no raw version names or addresses in profiles");
        settings = JsonSerializer.Deserialize<PlayerSettings>(json)!;
        MediaSource? Pick(MediaItem item, params MediaSource[] choices) =>
            MediaVersions.Preferred(item, choices, settings.VersionPreference, settings.VersionFor(server, item));
        Check(Pick(next, replacement, fast, small) == small && Pick(next, small, fast, replacement) == small,
            "match technical traits across episodes, using bitrate to resolve multiple encodes");
        Check(Pick(movie, fast, small) == fast && settings.VersionFor(other, next) == null &&
            settings.VersionFor(server, new() { Type = "Episode", SeriesId = "another", Id = "ep7" }) == null,
            "movies, series and libraries have independent choices");
        var sameName = Version("renamed", "s01e06", 9_000_000);
        Check(Pick(next, fast, small, sameName) == sameName, "stable edition names take priority over a closer bitrate");
        var denied = new MediaSource { Id = "old-id", SupportsDirectPlay = false, SupportsDirectStream = false, SupportsTranscoding = false };
        var different = Version("another", "other", 8_000_000, 1280);
        Check(Pick(next, denied, different, fast) == fast &&
            Pick(next, small, Version("twin", "twin", 6_100_000), fast) == fast,
            "missing, unplayable and ambiguous editions follow the global preference");
        settings.RememberVersion(server, movie, small);
        Check(Pick(movie, fast, small) == small && Pick(movie, fast, replacement) == fast,
            "last explicit movie selection wins without substituting a different cut");

        var api = new MockApi();
        using var http = new HttpClient(api);
        var client = Client(http);
        const string route = "Items/ep7/PlaybackInfo";
        var choice = settings.VersionFor(server, next);
        Task<PlaybackTicket> Prepare(MediaItem item) =>
            client.PrepareAsync(item, null, settings.VersionPreference, default, remembered: choice);
        api.Expect(HttpMethod.Post, route, JsonSerializer.Serialize(new { MediaSources = new[] { fast, small } }), call =>
            Check(call.Body.GetProperty("MediaSourceId").GetString() == small.Id, "request this episode's own file ID"));
        Check((await Prepare(next)).Source.Id == small.Id, "remembered choice overrides a higher bitrate");
        api.Expect(HttpMethod.Post, route, JsonSerializer.Serialize(new { MediaSources = new[] { fast, small } }));
        Check((await Prepare(new() { Type = "Episode", Id = "ep7", SeriesId = "series" })).Source.Id == small.Id,
            "playback negotiation can supply the missing versions");
        api.Expect(HttpMethod.Post, route, status: HttpStatusCode.NotFound);
        api.Expect(HttpMethod.Post, route, JsonSerializer.Serialize(new { MediaSources = new[] { different, fast } }));
        Check((await Prepare(next)).Source.Id == fast.Id && settings.VersionFor(server, next) == choice,
            "a removed version retries without pinning a temporary fallback");
        api.Done();
        settings.Forget(server);
        Check(settings.VersionChoices.Count == 1 && settings.VersionFor(other, movie) != null &&
            settings.VersionFor(server, next) == null, "removing a source clears only its saved editions");
    }

    private static async Task PlaybackFallbacksAsync()
    {
        var api = new MockApi();
        using var http = new HttpClient(api);
        var client = Client(http);
        var item = new MediaItem
        {
            Id = "ep7",
            MediaStreams = [new MediaTrack { Type = "Subtitle", Codec = "srt", IsExternal = true, Index = 8 }]
        };
        const string route = "Items/ep7/PlaybackInfo";
        api.Expect(HttpMethod.Post, route, """{"MediaSources":[{"Id":"v+1 & 2"}]}""");
        var fallback = await client.PrepareAsync(item);
        Check(!fallback.Transcoding && fallback.Media.Address.AbsolutePath == Root + "Videos/ep7/stream" &&
            Guid.TryParseExact(fallback.SessionId, "N", out _), "static fallback and generated session id");
        var query = Call.Parse(fallback.Media.Address);
        query.Has("Static", "true");
        query.Has("MediaSourceId", "v+1 & 2");
        query.Has("PlaySessionId", fallback.SessionId);
        query.Has("DeviceId", Device);
        Check(fallback.Subtitles.Single().Index == 8, "use item-level tracks when source tracks are absent");

        api.Expect(HttpMethod.Post, route, """
            {"MediaSources":[{"Id":"hls","SupportsDirectPlay":false,"SupportsDirectStream":false,
            "SupportsTranscoding":true,"TranscodingUrl":"Videos/ep7/master.m3u8?profile=h264"}]}
            """);
        var hls = await client.PrepareAsync(item);
        Check(hls.Transcoding && hls.Subtitles.Count == 0 &&
            hls.Media.Address.PathAndQuery == Root + "Videos/ep7/master.m3u8?profile=h264",
            "use the supplied HLS stream without duplicating source subtitles");
        api.Expect(HttpMethod.Post, route, """{"MediaSources":[null,{"Id":"ok","DirectStreamUrl":"Videos/ep7/ok"}]}""");
        var recovered = await client.PrepareAsync(item, "ok");
        Check(recovered.Source.Id == "ok" && recovered.Media.Address.AbsolutePath == Root + "Videos/ep7/ok",
            "an absent source cannot hide the requested valid version");
        foreach (string failure in new[]
        {
            """{"ErrorCode":"NoCompatibleStream","MediaSources":[{"Id":"bad"}]}""",
            """{"MediaSources":[]}""",
            """{"MediaSources":null}""",
            """{"MediaSources":[null]}""",
            """{"MediaSources":[{"Id":"denied","SupportsDirectPlay":false,"SupportsDirectStream":false}]}"""
        })
        {
            api.Expect(HttpMethod.Post, route, failure);
            await ThrowsAsync<ServiceException>(() => client.PrepareAsync(item));
        }
        api.Done();
    }

    private static EmbyClient Client(HttpClient http) => new(http, new LibrarySource
    {
        Address = Origin + Root,
        ServerId = "server-1",
        Kind = SourceKind.Emby,
        UserId = "user-42",
        Secret = Token
    }, Device);

    private static void Check(bool condition, string feature)
    {
        if (!condition) throw new InvalidOperationException("Emby: " + feature);
    }

    private static async Task<T> ThrowsAsync<T>(Func<Task> operation) where T : Exception
    {
        try { await operation(); }
        catch (T error) { return error; }
        throw new InvalidOperationException("Emby: expected " + typeof(T).Name);
    }

    private sealed record Call(Dictionary<string, string> Query, JsonElement Body)
    {
        public static Call Parse(Uri uri, JsonElement body = default)
        {
            // Split before form decoding. An escaped & or + must stay inside its original value.
            var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Split('=', 2))
                .ToDictionary(p => WebUtility.UrlDecode(p[0]), p => WebUtility.UrlDecode(p[1]));
            return new Call(query, body);
        }

        public void Has(string name, string value) =>
            Check(Query.GetValueOrDefault(name) == value, "query field " + name);
        public void Omits(params string[] names) =>
            Check(!names.Any(Query.ContainsKey), "omit optional query fields");
        public void Includes(string name, params string[] values) =>
            Check(values.All(Query[name].Split(',').Contains), "requested fields " + name);
    }

    private sealed class MockApi : HttpMessageHandler
    {
        private sealed record Step(HttpMethod Method, string Path, string Response, Action<Call>? Inspect,
            HttpStatusCode Status, bool Guest, HttpContent? Content);
        private readonly Queue<Step> _pending = new();

        public void Expect(HttpMethod method, string path, string response = "{}", Action<Call>? inspect = null,
            HttpStatusCode status = HttpStatusCode.OK, bool guest = false, HttpContent? content = null)
        {
            _pending.Enqueue(new Step(method, path.StartsWith('/') ? path : Root + path, response, inspect, status, guest, content));
        }

        public void Done() => Check(_pending.Count == 0, "a required API request was never sent");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!_pending.TryDequeue(out var step)) throw new InvalidOperationException("Unexpected Emby request.");
            var uri = request.RequestUri!;
            Check(request.Method == step.Method && uri.GetLeftPart(UriPartial.Authority) == Origin &&
                uri.AbsolutePath == step.Path && uri.Fragment == "", "method and path for " + step.Path);
            var url = Uri.UnescapeDataString(uri.AbsoluteUri);
            Check(!url.Contains(Token) && !url.Contains("fixture-pass") && !url.Contains(UserName),
                "no private login data in an API URL");
            var identity = request.Headers.GetValues("Authorization").Single();
            Check(identity.StartsWith("Emby ", StringComparison.Ordinal) && identity.Contains("Client=\"LovisPlayer\"") &&
                identity.Contains($"DeviceId=\"{Uri.EscapeDataString(Device)}\"") && !identity.Contains(Token) &&
                !request.Headers.ToString().Contains("fixture-pass"), "device identity and safe headers");
            bool hasToken = request.Headers.TryGetValues("X-Emby-Token", out var tokens);
            Check(step.Guest ? !hasToken && !identity.Contains("UserId=") && !request.Headers.ToString().Contains(Token) :
                hasToken && tokens!.Single() == Token && identity.Contains("UserId=\"user-42\""),
                "only authenticated routes receive the account token");

            if (request.Method != HttpMethod.Post)
                Check(request.Content == null, "queries and deletions have no request body");
            JsonElement body = default;
            if (request.Content != null)
            {
                long? declared = request.Content.Headers.ContentLength;
                var data = await request.Content.ReadAsByteArrayAsync(ct);
                Check(request.Content.Headers.ContentType?.MediaType == "application/json" &&
                    declared == data.Length && request.Headers.TransferEncodingChunked != true,
                    "known-length JSON requests");
                var text = Encoding.UTF8.GetString(data);
                Check(!text.Contains(Token) && (step.Path.EndsWith(Login, StringComparison.Ordinal) ||
                    !text.Contains("fixture-pass")), "no token or unrelated password in JSON");
                body = JsonSerializer.Deserialize<JsonElement>(data);
            }
            step.Inspect?.Invoke(Call.Parse(uri, body));
            return new HttpResponseMessage(step.Status)
            {
                Content = step.Content ?? new StringContent(step.Response, Encoding.UTF8, "application/json")
            };
        }
    }
}
