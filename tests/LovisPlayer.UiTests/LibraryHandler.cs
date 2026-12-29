using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Windows;
using LovisPlayer.Core;

namespace LovisPlayer.UiTests;

internal sealed class LibraryHandler : HttpMessageHandler
{
    public Func<string, CancellationToken, Task>? BeforeReply { get; set; }
    public bool WithRecommendations { get; set; }
    public TimeSpan MovieResume { get; init; }
    public int GalleryCount { get; init; } = 12;
    public int RandomQueries, IdsQueries;
    public bool BrokenRecommendations;
    private readonly byte[] _art = LoadArt();
    private readonly ConcurrentDictionary<string, bool> _played = new();
    private static string EpisodeId(int season, int index) =>
        season == 1 ? $"Episode-{index}" : $"Episode-S{season}-{index}";
    private volatile FixtureLogos? _logos;
    internal FixtureStills? Stills { get; private set; }
    private int _logoRequests, _movieLogoRequests, _seriesLogoRequests, _pngLogoRequests;
    public int LogoRequests => Volatile.Read(ref _logoRequests);
    public int MovieLogoRequests => Volatile.Read(ref _movieLogoRequests);
    public int SeriesLogoRequests => Volatile.Read(ref _seriesLogoRequests);
    public int PngLogoRequests => Volatile.Read(ref _pngLogoRequests);

    public void UseTitleArt()
    {
        Application.Current.Dispatcher.VerifyAccess();
        Stills ??= new FixtureStills();
        _logos ??= new FixtureLogos();
    }

    internal static LibrarySource CreateSource() => new()
    {
        Name = "集成测试",
        UserName = "测试用户",
        Kind = SourceKind.Emby,
        Address = "https://test.invalid/emby/",
        UserId = "fixture",
        ServerId = "test",
        Secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24))
    };

    private static byte[] LoadArt()
    {
        using var stream = Application.GetResourceStream(new Uri("pack://application:,,,/LovisPlayer;component/Assets/Horizon.png")).Stream;
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string path = request.RequestUri!.AbsolutePath;
        string query = Uri.UnescapeDataString(request.RequestUri.Query);
        var logos = _logos;
        bool logo = logos != null && path.Contains("/Images/Logo", StringComparison.Ordinal);
        byte[]? titleArt = null;
        // Count requests as soon as they arrive, including canceled or deliberately delayed loads.
        if (logo)
        {
            Interlocked.Increment(ref _logoRequests);
            if (query.Contains("Format=Png", StringComparison.OrdinalIgnoreCase)) Interlocked.Increment(ref _pngLogoRequests);
            if (path == "/emby/Items/Movie-1/Images/Logo/0")
            {
                Interlocked.Increment(ref _movieLogoRequests);
                titleArt = logos!.Movie;
            }
            else if (path == "/emby/Items/Series-1/Images/Logo/0")
            {
                Interlocked.Increment(ref _seriesLogoRequests);
                titleArt = logos!.Series;
            }
        }
        await Task.Delay(8, cancellationToken);
        if (BeforeReply is { } delay) await delay(path, cancellationToken);
        if (path.Split('/') is ["", "emby", "Users", "fixture", "PlayedItems", var itemId])
        {
            if (request.Method != HttpMethod.Post && request.Method != HttpMethod.Delete)
                return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
            bool played = request.Method == HttpMethod.Post;
            if (itemId is "Season-1" or "Season-2")
            {
                int target = itemId == "Season-1" ? 1 : 2;
                for (int i = 1; i <= 8; i++) _played[EpisodeId(target, i)] = played;
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { ItemId = itemId, Played = played }) };
            }
            _played[itemId] = played;
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        if (logo)
        {
            if (titleArt == null) return new HttpResponseMessage(HttpStatusCode.NotFound);
            var image = new ByteArrayContent(titleArt);
            image.Headers.ContentType = new("image/png");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = image };
        }
        if (path.Contains("/Images/", StringComparison.Ordinal))
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Stills?.Response(path) ?? _art) };
        int season = query.Contains("SeasonId=Season-2", StringComparison.Ordinal) ||
            path.Contains("/Items/Episode-S2-", StringComparison.Ordinal) ? 2 : 1;
        string ItemId(int i, string type) => type == "Episode" ? EpisodeId(season, i) : $"{type}-{i}";
        string Title(int i, string type) => type switch
        {
            "Movie" => i switch
            {
                1 => "潮汐以外",
                2 => "星海航行日志：我们穿过群山之后，在第三次日出前看见远方亮起的信号",
                3 => "无声的冬至",
                4 => "返航窗口",
                _ => $"巡航日记 · {i:D2}"
            },
            "Series" => i == 1 ? "星环观测站" : $"地平线档案 · {i:D2}",
            "Episode" => new[] { "涨潮之前", "越过山脊", "远航信标", "来自另一侧的风", "未读消息", "观星台", "暮色中的船队", "启程" }[i - 1],
            "Season" => $"第 {i} 季",
            "CollectionFolder" => i == 1 ? "电影" : "剧集",
            _ => $"{type} {i}"
        };
        object[]? Sources(int i, string type)
        {
            if (type is not ("Episode" or "Movie")) return null;
            object original = new
            {
                Id = $"source-{i}",
                Name = "原始版本",
                Container = "mkv",
                Size = (3L + i) << 30,
                Bitrate = i == 1 ? 18_000_000 : 8_600_000,
                DefaultAudioStreamIndex = 2
            };
            if (i != 1) return [original];
            return [original, new
            {
                Id = "alternate", Name = "轻量版本 · 中文配音", Container = "mp4", Size = 1L << 30, Bitrate = 6_000_000,
                RunTimeTicks = TimeSpan.FromMinutes(type == "Episode" ? 72 : 88).Ticks,
                MediaStreams = new object[]
                {
                    new { Type = "Video", Width = 1920, Codec = "h264", VideoRange = "SDR", BitDepth = 8 },
                    new { Type = "Audio", Index = 1, Codec = "aac", Channels = 2 }
                }
            }];
        }
        object? Tags(int i, string type)
        {
            if (i == 3 && type == "Movie") return null;
            if (logos != null && i == 1 && type is "Movie" or "Series")
                return new { Primary = "fixture", Logo = type == "Movie" ? FixtureLogos.MovieTag : FixtureLogos.SeriesTag };
            return new { Primary = "fixture" };
        }
        bool InheritsLogo(string type) => logos != null && type is "Episode" or "Season" &&
            (!path.Contains("/Shows/Series-", StringComparison.Ordinal) || path.Contains("/Shows/Series-1/", StringComparison.Ordinal));
        object Item(int i, string type) => new
        {
            Name = Title(i, type),
            SeriesName = type == "Episode" ? Title(1, "Series") : null,
            CollectionType = type == "CollectionFolder" ? i == 1 ? "movies" : "tvshows" : null,
            UserData = _played.TryGetValue(ItemId(i, type), out var played)
                ? new { PlaybackPositionTicks = 0L, Played = played }
                : type == "Movie" && i == 1 && MovieResume > TimeSpan.Zero
                ? new { PlaybackPositionTicks = MovieResume.Ticks, Played = false }
                : type == "Episode" && path.EndsWith("/Resume", StringComparison.Ordinal)
                ? new { PlaybackPositionTicks = TimeSpan.FromMinutes(8 + i * 13).Ticks, Played = false } : null,
            Overview = "海面上浮现一颗陌生的星球。独自守在观测站的探险家，收到了一段来自群山背后的无线电信号。",
            Id = ItemId(i, type),
            Type = type,
            SeriesId = type == "Episode" ? "Series-1" : null,
            SeriesPrimaryImageTag = logos != null && type == "Episode" ? "fixture" : null,
            ParentIndexNumber = season,
            SeasonId = type == "Episode" ? $"Season-{season}" : null,
            IndexNumber = i,
            ProductionYear = 2026,
            Genres = new[] { "剧情", "科幻" },
            BackdropImageTags = i == 3 && type == "Movie" ? null : new[] { "fixture" },
            ImageTags = Tags(i, type),
            ParentLogoItemId = InheritsLogo(type) ? "Series-1" : null,
            ParentLogoImageTag = InheritsLogo(type) ? FixtureLogos.SeriesTag : null,
            CommunityRating = 8.2,
            RunTimeTicks = TimeSpan.FromMinutes(88).Ticks,
            People = type == "Movie" ? Enumerable.Range(0, 8).Select(j => new
            {
                Name = j == 0 ? "测试导演" : $"测试演员 {j}",
                Type = j == 0 ? "Director" : "Actor",
                Id = j == 7 ? null : $"p-{j}",
                Role = j == 0 ? null : $"角色 {j}"
            }).ToArray() : null,
            MediaSources = Sources(i, type),
            MediaStreams = new object[]
            {
                new
                {
                    Type = "Video", ColorTransfer = "smpte2084", Width = i % 3 == 0 ? 1920 : 3840, Codec = "hevc",
                    BitDepth = 10, ExtendedVideoType = i % 4 == 0 ? "DolbyVision" : null
                },
                new { Type = "Audio", Index = 1, Codec = "aac", Channels = 2, ChannelLayout = "stereo" },
                new { Type = "Audio", Index = 2, Codec = "eac3", Channels = 6, ChannelLayout = "5.1(side)" }
            }
        };
        object Items(string type, int count) => new { Items = Enumerable.Range(1, count).Select(i => Item(i, type)).ToArray(), TotalRecordCount = count };
        if (path == "/emby/Users/fixture/Items" && query.Contains("IncludeItemTypes=Movie,Series") && query.Contains("ImageTypes=Backdrop"))
        {
            if (BrokenRecommendations) return new(HttpStatusCode.OK) { Content = new StringContent("{") };
            if (query.Contains("SortBy=Random")) Interlocked.Increment(ref RandomQueries);
            else if (query.Contains("Ids=")) Interlocked.Increment(ref IdsQueries);
            // Same-day lookups deliberately return a different order.
            var candidates = Enumerable.Range(1, Math.Min(18, GalleryCount)).Where(i => i != 3).Select(i => Item(i, "Movie"));
            if (query.Contains("Ids=")) candidates = candidates.Reverse();
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { Items = candidates }) };
        }
        // Always honor the episode number, including tests with title art disabled.
        int DetailIndex(int max = 12) => int.TryParse(path.AsSpan(path.LastIndexOf('-') + 1), out int i)
            ? Math.Clamp(i, 1, max) : 1;
        object data = path switch
        {
            "/emby/System/Info/Public" => new { Id = "test", ServerName = "集成测试" },
            "/emby/Items/Movie-1/PlaybackInfo" => new { PlaySessionId = "movie", MediaSources = Sources(1, "Movie") },
            "/emby/Items/Episode-1/PlaybackInfo" => new { PlaySessionId = "first", MediaSources = Sources(1, "Episode") },
            "/emby/Items/Episode-2/PlaybackInfo" => new { PlaySessionId = "next", MediaSources = Sources(2, "Episode") },
            "/emby/Items/Filters" => new { Genres = new object[] { "科幻", new { Name = "剧情", Id = 19 }, "", "科幻" }, Years = new[] { 2026, 2021, 2026, 0 } },
            "/emby/Users/fixture/Views" => Items("CollectionFolder", 2),
            "/emby/Users/fixture/Items/Resume" => Items("Episode", 4),
            "/emby/Shows/NextUp" => Items("Episode", 1),
            "/emby/Users/fixture/Items" when query.Contains("IsFavorite") => Items("Movie", 0),
            "/emby/Users/fixture/Items" when query.Contains("PersonIds=p-0") && !query.Contains("Person=") => Items("Movie", 2),
            "/emby/Users/fixture/Items" when query.Contains("Person=测试演员 7") => Items("Movie", 3),
            "/emby/Users/fixture/Items" => Items(query.Contains("Types=Series") ? "Series" : "Movie", GalleryCount),
            _ when path.Contains("/Items/Movie-") && !path.EndsWith("/Similar") => Item(DetailIndex(), "Movie"),
            _ when path.Contains("/Items/Series-") && !path.EndsWith("/Similar") => Item(DetailIndex(), "Series"),
            _ when path.Contains("/Items/Episode-") && !path.EndsWith("/Similar") => Item(DetailIndex(8), "Episode"),
            _ when logos != null && path.Contains("/Items/Season-") && !path.EndsWith("/Similar") => Item(DetailIndex(2), "Season"),
            _ when WithRecommendations && path.EndsWith("/Similar") => Items("Movie", 7),
            _ when path.EndsWith("/Seasons") => Items("Season", 2),
            _ when path.EndsWith("/Episodes") => Items("Episode", 8),
            _ => Items("Movie", 0)
        };
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(data) };
    }
}
