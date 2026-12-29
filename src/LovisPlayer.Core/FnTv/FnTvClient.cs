using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LovisPlayer.Core;

internal sealed record FnTvTracks(string Video, string Audio, string Subtitle, bool MissingDuration)
{
    private int _requested;
    internal bool TryRequestDuration() => MissingDuration && Interlocked.Exchange(ref _requested, 1) == 0;
}

public sealed class FnTvClient
{
    private readonly HttpClient _http;
    private readonly LibrarySource _source;
    private readonly Uri _root;
    private readonly Func<CancellationToken, Task> _verify;

    // Null selects server progress. An empty snapshot means this device has no history.
    private readonly Func<HistoryEntry[]?>? _history;

    internal FnTvClient(HttpClient http, LibrarySource source, Func<CancellationToken, Task> verify,
        Func<HistoryEntry[]?>? history = null)
    {
        _http = http;
        _source = source;
        _root = Address(source.Address);
        _verify = verify;
        _history = history;
    }

    private static Uri Address(string address)
    {
        address = address.Trim();
        // Only the bare IP shorthand implies port 8005. A saved HTTP URI loses an explicit :80.
        if (!address.Contains("://"))
            address = "http://" + (address.Contains(':') ? address : address.TrimEnd('/') + ":8005");
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || !Endpoints.IsWeb(uri) ||
            uri.Port <= 0 || uri.UserInfo != "" || uri.PathAndQuery != "/" || uri.Fragment != "" ||
            !IPAddress.TryParse(uri.Host, out var ip) ||
            ip.GetAddressBytes() is not ([10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _]))
            throw new ArgumentException("请输入局域网 IPv4 地址，例如 http://192.168.1.20:8005。");
        return uri;
    }

    public static async Task<LibrarySource> LoginAsync(HttpClient http, string address, string user,
        string password, string deviceId, CancellationToken ct = default)
    {
        user = user.Trim();
        if (user.Length == 0 || password.Length == 0) throw new ArgumentException("请输入飞牛用户名和密码。");
        var root = Address(address);
        var client = new FnTvClient(http, new() { Address = root.AbsoluteUri }, _ => Task.CompletedTask);
        var info = await client.CallAsync("server/info", ct, anonymous: true).ConfigureAwait(false);
        string id = Required(info, "guid");
        var login = await client.CallAsync("login", ct, new
        {
            username = user, password, nonce = Nonce(), app_name = "trimemedia-web"
        }, anonymous: true).ConfigureAwait(false);
        return new()
        {
            Kind = SourceKind.Emby, IsFnTv = true, Address = root.AbsoluteUri,
            Name = Text(info, "name") ?? "飞牛影视", ServerId = id, DeviceId = deviceId,
            UserId = user, UserName = user, Secret = Required(login, "token")
        };
    }

    internal async Task<string> ServerIdAsync(CancellationToken ct) =>
        Required(await CallAsync("server/info", ct, anonymous: true).ConfigureAwait(false), "guid");

    private static string Nonce() => RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
    private static string Md5(string value) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(value)));

    private HttpRequestMessage Request(string path, object? body = null, bool anonymous = false)
    {
        var uri = new Uri(_root, "v/api/v1/" + path);
        var json = body == null ? "" : JsonSerializer.Serialize(body);
        var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, uri);
        if (body != null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        // FnTV v1 signs the exact UTF-8 request body and path, excluding the query.
        const string key = "NDzZTVxnRKP8Z0jXg1VAMonaG8akvh";
        const string suffix = "16CCEB3D-AB42-077D-36A1-F355324E4237";
        string nonce = Nonce();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string sign = Md5($"{key}_{uri.AbsolutePath}_{nonce}_{now}_{Md5(json)}_{suffix}");
        request.Headers.Add("Authx", $"nonce={nonce}&timestamp={now}&sign={sign}");
        request.Headers.Add("Cookie", "mode=relay");
        if (!anonymous) request.Headers.TryAddWithoutValidation("Authorization", _source.Secret);
        return request;
    }

    private async Task<JsonElement> CallAsync(string path, CancellationToken ct, object? body = null, bool anonymous = false)
    {
        if (!anonymous) await _verify(ct).ConfigureAwait(false);
        using var request = Request(path, body, anonymous);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        ct = timeout.Token;
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        ServiceException.Check(response);
        await response.Content.LoadIntoBufferAsync(16 * 1024 * 1024, ct).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            var root = doc.RootElement;
            if (Text(root, "code") != "0" || !root.TryGetProperty("data", out var data))
                throw new ServiceException(anonymous ? "飞牛影视连接失败，请检查地址、账号密码和版本。" : "飞牛影视请求失败，请检查权限或重新登录。");
            return data.Clone();
        }
        catch (JsonException) { throw new ServiceException("飞牛影视返回了无效的响应。"); }
    }

    private static string? Text(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) &&
        !string.IsNullOrWhiteSpace(value.ToString()) ? value.ToString() : null;

    private static string Required(JsonElement obj, string key) =>
        Text(obj, key) ?? throw new ServiceException($"飞牛影视响应缺少 {key}。");

    private static int? Number(JsonElement obj, string key) =>
        int.TryParse(Text(obj, key), out int n) ? n : null;

    private static MediaItem Map(JsonElement row, string? series = null)
    {
        if (row.ValueKind != JsonValueKind.Object) throw new ServiceException("飞牛影视返回了无效的媒体信息。");
        string type = Text(row, "type") switch { "TV" => "Series", null => "CollectionFolder", var t => t };
        bool episode = type == "Episode";
        string? poster = Text(row, "poster");
        if (poster == null && row.TryGetProperty("posters", out var posters))
            poster = posters.ValueKind switch
            {
                JsonValueKind.String => posters.GetString(),
                JsonValueKind.Array when posters.GetArrayLength() > 0 && posters[0].ValueKind == JsonValueKind.String
                    => posters[0].GetString(),
                _ => null
            };
        return new()
        {
            Id = Required(row, "guid"), Type = type, Name = Text(row, "title") ?? Text(row, "name") ?? "",
            IsFolder = type is "Series" or "Season" or "CollectionFolder" or "Directory",
            CollectionType = Text(row, "category") switch { "TV" => "tvshows", "Movie" => "movies", _ => null },
            SeriesId = episode ? series ?? Text(row, "grand_guid") : type == "Season" ? Text(row, "parent_guid") : null,
            SeasonId = episode ? Text(row, "parent_guid") : null, SeriesName = Text(row, "tv_title"),
            IndexNumber = Number(row, episode ? "episode_number" : "season_number"),
            ParentIndexNumber = Number(row, "season_number"), ProductionYear = DateOnly.TryParse(Text(row, "release_date"), out var date) ? date.Year : null,
            CommunityRating = double.TryParse(Text(row, "vote_average"), System.Globalization.CultureInfo.InvariantCulture,
                out var rating) ? rating : null,
            Overview = Text(row, "overview"), RunTimeTicks = Number(row, "duration") * TimeSpan.TicksPerSecond,
            ImageTags = poster == null ? null : new() { ["Primary"] = poster },
            UserData = new()
            {
                PlaybackPositionTicks = (Number(row, "ts") ?? Number(row, "watched_ts") ?? 0) * TimeSpan.TicksPerSecond,
                Played = (Number(row, "watched") ?? Number(row, "is_watched")) == 1, IsFavorite = Number(row, "is_favorite") == 1
            }
        };
    }

    internal HttpRequestMessage ImageRequest(ArtReference art)
    {
        var parts = (art.Tag ?? "").Trim('/').Split('/');
        if (parts.Any(x => x is "" or "." or "..")) throw new ServiceException("无效的飞牛海报地址。");
        return Request("sys/img/" + string.Join("/", parts.Select(Uri.EscapeDataString)) + $"?w={Math.Clamp(art.Size, 64, 3840)}");
    }

    private void ApplyLocal(MediaItem item, HistoryEntry[] history)
    {
        var entry = history.FirstOrDefault(h => h.SourceId == _source.Key && h.ItemId == item.Id);
        var progress = item.UserData ??= new();
        progress.Played = entry?.Completed == true;
        progress.PlaybackPositionTicks = TimeSpan.FromSeconds(entry?.Resume ?? 0).Ticks;
    }

    internal Task<ItemPage> ResumeAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_history?.Invoke() is not { } history) return ListAsync("play/list", ct);
        // Record inserts newest first. Collapse only the shelf, never the per-episode history.
        var entries = history.Where(h => h.SourceId == _source.Key && h.Resume > 0).ToArray();
        var seriesIds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in entries)
            if (entry.SeriesId is { Length: > 0 } id && SeriesTitle(entry) is { } title)
                seriesIds.TryAdd(title, id);

        string ResumeKey(HistoryEntry entry)
        {
            if (entry.EmbyType == "Episode")
            {
                if (entry.SeriesId is { Length: > 0 } id) return "series:" + id;
                if (SeriesTitle(entry) is { } title)
                    return seriesIds.TryGetValue(title, out var known) ? "series:" + known : "title:" + title;
            }
            return "item:" + entry.ItemId;
        }

        // Older profiles only have the formatted MediaItem.FullTitle.
        static string? SeriesTitle(HistoryEntry entry)
        {
            var match = System.Text.RegularExpressions.Regex.Match(entry.Title, @"^(.+?)   S[0-9]+E[0-9]+  ");
            return match.Success ? match.Groups[1].Value : null;
        }

        var items = entries.DistinctBy(ResumeKey)
            .Select(h => new MediaItem
            {
                Id = h.ItemId, Name = h.Title, Type = h.EmbyType ?? "Video",
                RunTimeTicks = TimeSpan.FromSeconds(h.Duration).Ticks,
                ImageTags = string.IsNullOrEmpty(h.PosterTag) ? null : new() { ["Primary"] = h.PosterTag },
                UserData = new() { PlaybackPositionTicks = TimeSpan.FromSeconds(h.Resume).Ticks }
            }).ToList();
        return Task.FromResult(new ItemPage { Items = items, TotalRecordCount = items.Count });
    }

    internal async Task<MediaItem> ItemAsync(string id, CancellationToken ct)
    {
        var row = await CallAsync("item/" + Uri.EscapeDataString(id), ct).ConfigureAwait(false);
        string? series = null;
        if (Text(row, "type") == "Episode" && Text(row, "grand_guid") == null && Text(row, "parent_guid") is { } season)
        {
            var parent = await CallAsync("item/" + Uri.EscapeDataString(season), ct).ConfigureAwait(false);
            series = Text(parent, "parent_guid");
        }
        var item = Map(row, series);
        if (_history?.Invoke() is { } history) ApplyLocal(item, history);
        else if (item.IsVideo)
        {
            var info = await PlayInfoAsync(id, ct).ConfigureAwait(false);
            if (Number(info, "ts") is int seconds)
                item.UserData!.PlaybackPositionTicks = seconds * TimeSpan.TicksPerSecond;
        }
        return item;
    }

    internal async Task<ItemPage> ListAsync(string path, CancellationToken ct, object? body = null, string? series = null)
    {
        var data = await CallAsync(path, ct, body).ConfigureAwait(false);
        var rows = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("list", out var list) ? list : data;
        if (rows.ValueKind != JsonValueKind.Array) throw new ServiceException("飞牛影视返回了无效的媒体列表。");
        var items = rows.EnumerateArray().Select(row => Map(row, series)).ToList();
        if (_history?.Invoke() is { } history)
            foreach (var item in items) ApplyLocal(item, history);
        return new() { Items = items, TotalRecordCount = Number(data, "total") ?? items.Count };
    }

    internal async Task<ItemPage> EpisodesAsync(string series, string? season, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(season))
            return await ListAsync("episode/list/" + Uri.EscapeDataString(season), ct, series: series).ConfigureAwait(false);
        var seasons = await ListAsync("season/list/" + Uri.EscapeDataString(series), ct).ConfigureAwait(false);
        List<MediaItem> items = [];
        foreach (var s in seasons.Items)
            items.AddRange((await EpisodesAsync(series, s.Id, ct).ConfigureAwait(false)).Items);
        return new() { Items = items, TotalRecordCount = items.Count };
    }

    internal async Task<ItemPage> ItemsAsync(LibraryQuery query, CancellationToken ct)
    {
        if (query.Filter == "IsResumable")
        {
            var resume = await ResumeAsync(ct).ConfigureAwait(false);
            return Slice(resume.Items, query);
        }
        if (string.IsNullOrWhiteSpace(query.Search) && query.Filter == null)
            return await BrowseAsync(query, ct).ConfigureAwait(false);

        // v1 silently ignores keyword and status filters. Filter pages locally.
        List<MediaItem> matches = [];
        var seen = new HashSet<string>();
        for (int start = 0; ;)
        {
            var page = await BrowseAsync(query with { Start = start, Limit = 100 }, ct).ConfigureAwait(false);
            int before = seen.Count;
            foreach (var item in page.Items)
            {
                if (!seen.Add(item.Id)) continue;
                if (!string.IsNullOrWhiteSpace(query.Search) &&
                    !item.Name.Contains(query.Search.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
                if (query.Filter switch
                {
                    "IsFavorite" => item.UserData?.IsFavorite == true,
                    "IsPlayed" => item.UserData?.Played == true,
                    "IsUnplayed" => item.UserData?.Played != true,
                    _ => true
                }) matches.Add(item);
            }
            start += 100;
            if (start >= page.TotalRecordCount || seen.Count == before) break;
        }
        return Slice(matches, query);
    }

    private static ItemPage Slice(List<MediaItem> items, LibraryQuery query) => new()
    {
        Items = items.Skip(query.Start).Take(query.Limit).ToList(), TotalRecordCount = items.Count
    };

    internal async Task<ItemPage> RecommendationsAsync(DateOnly day, int librarySize, CancellationToken ct)
    {
        // v1 has no random sort. Use the combined movie/TV count and at most one
        // further page. Do not route this through the full-library status scan.
        var query = new LibraryQuery(Types: "Movie,Series", Limit: 18);
        ItemPage? first = null;
        if (librarySize <= 0)
        {
            first = await BrowseAsync(query, ct).ConfigureAwait(false);
            librarySize = first.TotalRecordCount;
        }
        int pages = (Math.Max(1, librarySize) - 1) / query.Limit + 1;
        int start = day.DayNumber % pages * query.Limit;
        var page = start == 0 && first != null ? first : await BrowseAsync(query with { Start = start }, ct).ConfigureAwait(false);
        var items = page.Items.ToArray();
        new Random(day.DayNumber).Shuffle(items);
        return new() { Items = [.. items], TotalRecordCount = librarySize };
    }

    private Task<ItemPage> BrowseAsync(LibraryQuery query, CancellationToken ct)
    {
        int size = Math.Clamp(query.Limit, 1, 150);
        var body = new Dictionary<string, object>
        {
            ["page"] = 1 + Math.Max(0, query.Start) / size, ["page_size"] = size,
            ["sort_column"] = "release_date", ["sort_type"] = query.Ascending ? "ASC" : "DESC",
            ["exclude_grouped_video"] = 1
        };
        if (!string.IsNullOrEmpty(query.Parent)) body["ancestor_guid"] = query.Parent;
        // Without a type filter FnTV counts seasons and individual episodes as library entries.
        // Filter on the server so totals and page boundaries match the poster wall.
        string[] types = query.Types switch
        {
            "Movie" or "Movie,BoxSet" => ["Movie"],
            "Series" => ["TV"],
            "Movie,Series" => ["Movie", "TV"],
            _ when !string.IsNullOrEmpty(query.Parent) && query.Recursive => ["Movie", "TV", "Directory", "Video"],
            _ => []
        };
        if (types.Length > 0) body["tags"] = new { type = types };
        return ListAsync("item/list", ct, body);
    }

    private Task<JsonElement> PlayInfoAsync(string id, CancellationToken ct) =>
        CallAsync("play/info", ct, new { item_guid = id });

    internal async Task<PlaybackTicket> PrepareAsync(MediaItem item, CancellationToken ct)
    {
        var info = await PlayInfoAsync(item.Id, ct).ConfigureAwait(false);
        var media = Required(info, "media_guid");
        var uri = new Uri(_root, "v/api/v1/media/range/" + Uri.EscapeDataString(media));
        var stream = new WebMedia(uri, new Dictionary<string, string>
        {
            ["Authorization"] = _source.Secret, ["Cookie"] = "mode=relay"
        });
        return new(item.Id, new() { Id = media }, Guid.NewGuid().ToString("N"), stream, [], false)
        {
            FnTracks = new(Text(info, "video_guid") ?? "", Text(info, "audio_guid") ?? "", Text(info, "subtitle_guid") ?? "",
                info.TryGetProperty("item", out var row) && Number(row, "duration") == 0)
        };
    }

    internal async Task ReportAsync(PlaybackTicket ticket, ProgressState state, string kind, CancellationToken ct)
    {
        if (kind == "Start" || ticket.FnTracks is not { } tracks || !double.IsFinite(state.Position) ||
            !double.IsFinite(state.Duration) || state.Duration <= 0) return;
        // FnTV stores whole seconds. A startup sample must not erase an existing resume point.
        if (state.Position < 1 && !(kind == "Stop" && state.ConfirmedRewind && state.Position == 0)) return;
        int seconds = (int)Math.Min(state.Position, state.Duration);
        var result = await CallAsync("play/record", ct, new
        {
            item_guid = ticket.ItemId, media_guid = ticket.Source.Id, video_guid = tracks.Video,
            audio_guid = tracks.Audio, subtitle_guid = tracks.Subtitle, resolution = "原画", bitrate = 0,
            ts = seconds, duration = (int)state.Duration
        }).ConfigureAwait(false);
        if (result.ValueKind == JsonValueKind.False) throw new ServiceException("飞牛影视未保存播放进度。");

        // Range playback skips FnTV's metadata scan. Never hold up Stop or the next episode for it.
        if (seconds > 0 && tracks.TryRequestDuration()) _ = RequestDurationAsync(ticket.Source.Id);
    }

    private async Task RequestDurationAsync(string mediaId)
    {
        using var scan = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            await CallAsync("stream", scan.Token, new
            {
                media_guid = mediaId, level = 1, ip = Guid.NewGuid().ToString("N"), nonce = Nonce(),
                header = new Dictionary<string, string[]> { ["User-Agent"] = ["LovisPlayer"] }
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ServiceException or HttpRequestException or OperationCanceledException
            or IOException or ObjectDisposedException)
        {
            // A failed metadata scan does not invalidate the saved resume point.
        }
    }
}
