using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LovisPlayer.Core;

public sealed record LibraryQuery(
    string? Parent = null,
    string? Search = null,
    string? Types = null,
    string? Filter = null,
    string Sort = "DateCreated",
    bool Ascending = false,
    int Start = 0,
    int Limit = 48,
    bool Recursive = true,
    string? Genre = null,
    int? Year = null,
    string? GenreId = null,
    string? PersonId = null,
    string? PersonName = null);

public enum ArtworkType { Poster, Backdrop, Thumb, Logo }
public sealed record ArtReference(string ItemId, string Type, string? Tag, int Size, int Index = 0);

/// <summary>A client is bound to exactly one origin, user and device. Never reuse its headers for another host.</summary>
public sealed partial class EmbyClient
{
    private const string ListFields = "Overview,Genres,PrimaryImageAspectRatio,ChildCount,MediaStreams,OriginalTitle,ProductionYear,CommunityRating";
    private const string DetailFields = ListFields + ",MediaSources,Chapters,People,ProviderIds,Studios";
    private const string AllTypes = "Movie,Series,BoxSet,Video";
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 64
    };

    private readonly FnTvClient? _fn;
    private readonly HttpClient _http;
    private readonly Uri _root;
    private readonly string _deviceId;
    private readonly string _user;
    public LibrarySource Server { get; }

    private readonly bool _verifySavedSession;
    private readonly SemaphoreSlim _identity = new(1, 1);
    private long _verifiedUntil;

    public EmbyClient(HttpClient http, LibrarySource server, string deviceId, bool verifySavedSession = false,
        Func<HistoryEntry[]?>? localFnTvHistory = null)
    {
        _http = http;
        _deviceId = server.DeviceId ?? deviceId;
        _verifySavedSession = verifySavedSession;
        Server = server;
        _root = new Uri(server.Address, UriKind.Absolute);
        if (server.Kind != SourceKind.Emby || !Endpoints.IsWeb(_root) || _root.UserInfo != "" ||
            server.UserId.Length == 0 || server.Secret.Length == 0)
            throw new ArgumentException("需要有效的 Emby 登录信息。");
        if (server.IsFnTv) _fn = new(http, server, EnsureVerifiedAsync, localFnTvHistory);
        _user = $"Users/{E(server.UserId)}";
    }

    public static async Task<LibrarySource> LoginAsync(HttpClient http, string address, string user, string password,
        string deviceId, CancellationToken ct = default)
    {
        user = user.Trim();
        if (user.Length == 0) throw new ArgumentException("请输入用户名。");
        var root = Endpoints.Normalize(address, emby: true);
        ServerInfo info;
        try
        {
            info = await PublicInfoAsync(http, root, deviceId, ct).ConfigureAwait(false);
        }
        catch (ServiceException e) when (e.Status == HttpStatusCode.NotFound)
        {
            // Certain reverse proxies already add /emby.
            root = new Uri(root, "../");
            info = await PublicInfoAsync(http, root, deviceId, ct).ConfigureAwait(false);
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, "Users/AuthenticateByName"));
        Identify(request, deviceId);
        request.Content = Body(new { Username = user, Pw = password });
        var auth = await ReadAsync<Authentication>(http, request, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(auth.AccessToken) || string.IsNullOrWhiteSpace(auth.User?.Id) ||
            !string.IsNullOrEmpty(auth.ServerId) && auth.ServerId != info.Id)
            throw new ServiceException("服务器返回的登录信息不完整或身份不一致。");
        return new LibrarySource
        {
            Address = root.AbsoluteUri,
            Name = string.IsNullOrWhiteSpace(info.ServerName) ? root.DnsSafeHost : info.ServerName,
            ServerId = info.Id,
            UserName = auth.User.Name ?? user,
            UserId = auth.User.Id,
            Secret = auth.AccessToken,
            Kind = SourceKind.Emby,
            DeviceId = deviceId
        };
    }

    public async Task VerifyServerAsync(CancellationToken ct = default)
    {
        Volatile.Write(ref _verifiedUntil, 0);
        var id = _fn != null ? await _fn.ServerIdAsync(ct).ConfigureAwait(false)
            : (await PublicInfoAsync(_http, _root, _deviceId, ct).ConfigureAwait(false)).Id;
        if (id != Server.ServerId)
            throw new ServiceException("该地址的服务器已更换，请重新登录。", HttpStatusCode.Unauthorized);
        Volatile.Write(ref _verifiedUntil, Environment.TickCount64 + 900_000);
    }

    // Saved sessions may be opened from history or a deep link before the home page loads.
    // Verify the server once per origin/account before attaching a token, sharing the result across images.
    public async Task EnsureVerifiedAsync(CancellationToken ct = default)
    {
        if (!_verifySavedSession || Environment.TickCount64 < Volatile.Read(ref _verifiedUntil)) return;
        await _identity.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Environment.TickCount64 >= Volatile.Read(ref _verifiedUntil))
                await VerifyServerAsync(ct).ConfigureAwait(false);
        }
        finally { _identity.Release(); }
    }

    public Task LogoutAsync(CancellationToken ct = default) =>
        _fn != null ? Task.CompletedTask : SendAsync(HttpMethod.Post, "Sessions/Logout", null, ct);

    public async Task<IReadOnlyList<MediaItem>> ViewsAsync(CancellationToken ct = default) =>
        _fn != null ? (await _fn.ListAsync("mediadb/list", ct).ConfigureAwait(false)).Items :
        (await GetAsync<ItemPage>($"{_user}/Views?IncludeExternalContent=false", ct).ConfigureAwait(false)).Items
        .Where(i => i.CollectionType is not ("music" or "books" or "photos" or "musicvideos" or "games" or "livetv")).ToList();

    public Task<MediaItem> ItemAsync(string id, CancellationToken ct = default) =>
        _fn != null ? _fn.ItemAsync(id, ct) : GetAsync<MediaItem>($"{_user}/Items/{E(id)}?Fields={DetailFields}", ct);

    public Task<ItemPage> ItemsAsync(LibraryQuery query, CancellationToken ct = default)
    {
        if (_fn != null) return _fn.ItemsAsync(query, ct);
        string? types = query.Types ?? (query.Recursive ? AllTypes : null);
        var parameters = Endpoints.Query(("ParentId", query.Parent), ("IncludeItemTypes", types),
            ("Recursive", query.Recursive ? "true" : "false"), ("StartIndex", Math.Max(0, query.Start).ToString()),
            ("Limit", Math.Clamp(query.Limit, 1, 150).ToString()), ("SortBy", query.Sort == "SortName" ? query.Sort : query.Sort + ",SortName"),
            ("SortOrder", query.Ascending ? "Ascending" : "Descending"),
            ("Fields", ListFields), ("Filters", query.Filter), ("SearchTerm", query.Search?.Trim()),
            ("Genres", query.GenreId == null ? query.Genre : null), ("GenreIds", query.GenreId),
            ("PersonIds", query.PersonId), ("Person", query.PersonId == null ? query.PersonName : null),
            ("Years", query.Year?.ToString()), ("ImageTypeLimit", "1"),
            ("EnableImageTypes", "Primary,Backdrop,Thumb,Logo"), ("EnableTotalRecordCount", "true"));
        return GetAsync<ItemPage>($"{_user}/Items?{parameters}", ct);
    }

    public Task<ItemPage> RecommendationsAsync(DateOnly day, bool hideWatched, CancellationToken ct)
    {
        var saved = Server.Recommendations;
        bool reuse = saved?.Matches(day, hideWatched) == true;
        if (_fn != null) return _fn.RecommendationsAsync(day, reuse ? saved!.LibrarySize : 0, ct);
        var parameters = Endpoints.Query(("IncludeItemTypes", "Movie,Series"), ("Recursive", "true"),
            ("ImageTypes", "Backdrop"), ("Filters", hideWatched ? "IsUnplayed" : null),
            ("Fields", ListFields), ("ImageTypeLimit", "1"), ("EnableTotalRecordCount", "false"),
            ("Limit", reuse ? "6" : "18"), ("SortBy", reuse ? null : "Random"),
            ("Ids", reuse ? string.Join(",", saved!.Ids) : null));
        return GetAsync<ItemPage>($"{_user}/Items?{parameters}", ct);
    }

    public Task<ItemPage> ResumeAsync(CancellationToken ct = default) =>
        _fn != null ? _fn.ResumeAsync(ct) : GetAsync<ItemPage>(
        $"{_user}/Items/Resume?Recursive=true&MediaTypes=Video&Limit=16&Fields={ListFields}&ImageTypeLimit=1", ct);

    public Task<ItemPage> NextUpAsync(string? seriesId, CancellationToken ct = default) =>
        _fn != null ? Task.FromResult(new ItemPage()) : GetAsync<ItemPage>(
        $"Shows/NextUp?UserId={E(Server.UserId)}&Limit=16" +
        (seriesId != null ? $"&SeriesId={E(seriesId)}" : $"&Fields={ListFields}"), ct);

    public Task<ItemPage> SeasonsAsync(string seriesId, CancellationToken ct = default) =>
        _fn != null ? _fn.ListAsync($"season/list/{E(seriesId)}", ct) : GetAsync<ItemPage>(
        $"Shows/{E(seriesId)}/Seasons?UserId={E(Server.UserId)}&IsMissing=false", ct);

    // The season strip and autoplay queue only need the default episode summary and user progress.
    // ItemAsync fetches file versions and streams once the user opens an episode or starts playback.
    public Task<ItemPage> EpisodesAsync(string seriesId, string? seasonId, CancellationToken ct = default) =>
        _fn != null ? _fn.EpisodesAsync(seriesId, seasonId, ct) : GetAsync<ItemPage>($"Shows/{E(seriesId)}/Episodes?UserId={E(Server.UserId)}&IsMissing=false" +
            (seasonId != null ? $"&SeasonId={E(seasonId)}" : ""), ct);

    public Task<ItemPage> SimilarAsync(string id, CancellationToken ct = default) =>
        _fn != null ? Task.FromResult(new ItemPage()) : GetAsync<ItemPage>(
        $"Items/{E(id)}/Similar?UserId={E(Server.UserId)}&Limit=12&Fields={ListFields}", ct);

    public Task SetFavoriteAsync(string id, bool favorite, CancellationToken ct = default) =>
        _fn != null ? throw new ServiceException("飞牛影视暂不支持修改收藏。") : SendAsync(favorite ? HttpMethod.Post : HttpMethod.Delete, $"{_user}/FavoriteItems/{E(id)}", null, ct);

    private sealed record PlayedResult(bool? Played, string? ItemId);

    public async Task SetPlayedAsync(string id, bool played, CancellationToken ct = default)
    {
        if (_fn != null) throw new ServiceException("飞牛影视暂不支持手动标记已看。");
        await EnsureVerifiedAsync(ct).ConfigureAwait(false);
        using var request = Request(played ? HttpMethod.Post : HttpMethod.Delete, $"{_user}/PlayedItems/{E(id)}");
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        ServiceException.Check(response);
        // Some servers acknowledge with 204. When Emby returns UserItemDataDto,
        // do not commit the local season if the server confirmed a different state.
        if (response.StatusCode == HttpStatusCode.NoContent || response.Content.Headers.ContentLength == 0) return;
        var result = await response.Content.ReadFromJsonAsync<PlayedResult>(Json, ct).ConfigureAwait(false);
        if (result?.Played != played || result.ItemId is { Length: > 0 } && result.ItemId != id)
            throw new ServiceException("服务器未确认观看状态，请刷新后重试。");
    }

    // ImageTags is a dictionary. JSON case-insensitive property binding does not apply
    // to its keys, and some servers or proxies camel-case even those keys.
    private static string? ImageTag(MediaItem item, string kind)
    {
        if (item.ImageTags is not { } tags) return null;
        if (tags.TryGetValue(kind, out string? exact) && !string.IsNullOrWhiteSpace(exact)) return exact;
        foreach (var (key, value) in tags)
            if (kind.Equals(key, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(value))
                return value;
        return null;
    }

    /// <summary>Resolve only tagged title art, keeping the owning item and its revision together for caching.</summary>
    public static ArtReference? Logo(MediaItem item, int size, MediaItem? series = null)
    {
        ArtReference? From(string? owner, string? tag) =>
            string.IsNullOrWhiteSpace(owner) || owner is "." or ".." || string.IsNullOrWhiteSpace(tag)
                ? null : new(owner, "Logo", tag, size);

        if (From(item.Id, ImageTag(item, "Logo")) is { } own) return own;

        // A compact episode/season record may omit the parent id or the whole parent image pair.
        // Never issue speculative requests based on a series id or a poster tag alone.
        bool child = item.Type is "Season" or "Episode";
        var parent = string.IsNullOrWhiteSpace(item.ParentLogoItemId) && child ? item.SeriesId : item.ParentLogoItemId;
        if (From(parent, item.ParentLogoImageTag) is { } inherited) return inherited;
        var seriesId = string.IsNullOrWhiteSpace(item.SeriesId) ? parent : item.SeriesId;
        if (child && !string.IsNullOrWhiteSpace(seriesId) && series is { IsSeries: true } && series.Id == seriesId)
            return Logo(series, size);
        return null;
    }

    public static ArtReference? Artwork(MediaItem item, ArtworkType type, int size)
    {
        if (type == ArtworkType.Logo) return Logo(item, size);
        bool seriesPoster = !string.IsNullOrWhiteSpace(item.SeriesId) && !string.IsNullOrWhiteSpace(item.SeriesPrimaryImageTag);
        if (type == ArtworkType.Poster)
        {
            if (item.IsEpisode && seriesPoster)
                return new(item.SeriesId!, "Primary", item.SeriesPrimaryImageTag!, size);
            if (ImageTag(item, "Primary") is { } poster) return new(item.Id, "Primary", poster, size);
        }
        else if (type == ArtworkType.Thumb)
        {
            if (ImageTag(item, "Thumb") is { } tag) return new(item.Id, "Thumb", tag, size);
            if (item.IsEpisode && ImageTag(item, "Primary") is { } primary)
                return new(item.Id, "Primary", primary, size);
        }
        if (item.BackdropImageTags?.FirstOrDefault() is { } backdrop) return new(item.Id, "Backdrop", backdrop, size);
        if (item.ParentBackdropItemId != null && item.ParentBackdropImageTags?.FirstOrDefault() is { } parent)
            return new(item.ParentBackdropItemId, "Backdrop", parent, size);
        if (ImageTag(item, "Primary") is { } fallback) return new(item.Id, "Primary", fallback, size);
        if (seriesPoster) return new(item.SeriesId!, "Primary", item.SeriesPrimaryImageTag!, size);
        return null;
    }

    public async Task<byte[]> ImageAsync(ArtReference art, CancellationToken ct = default)
    {
        var format = art.Type == "Logo" ? "Png" : "Jpg";
        ArgumentOutOfRangeException.ThrowIfNegative(art.Index);
        var path = $"Items/{E(art.ItemId)}/Images/{E(art.Type)}/{art.Index}?MaxWidth={Math.Clamp(art.Size, 64, 3840)}&Quality=88&Format={format}";
        if (art.Tag != null) path += $"&Tag={E(art.Tag)}";
        await EnsureVerifiedAsync(ct).ConfigureAwait(false);
        using var request = _fn != null ? _fn.ImageRequest(art) : Request(HttpMethod.Get, path);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(TimeSpan.FromSeconds(18));
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
        ServiceException.Check(response);
        await response.Content.LoadIntoBufferAsync(12 * 1024 * 1024, linked.Token).ConfigureAwait(false);
        return await response.Content.ReadAsByteArrayAsync(linked.Token).ConfigureAwait(false);
    }

    private static async Task<ServerInfo> PublicInfoAsync(HttpClient http, Uri root, string deviceId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(root, "System/Info/Public"));
        Identify(request, deviceId);
        var server = await ReadAsync<ServerInfo>(http, request, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(server.Id)) throw new ServiceException("此地址未返回有效的 Emby 服务器信息。");
        return server;
    }

    private static string E(string value) => Endpoints.Escape(value);
    private static string Identification(string deviceId, string? userId = null) =>
        $"Emby Client=\"LovisPlayer\", Device=\"Windows\", DeviceId=\"{E(deviceId)}\", Version=\"{Endpoints.ClientVersion}\"" +
        (userId != null ? $", UserId=\"{E(userId)}\"" : "");

    // Some reverse proxies reject chunked request bodies for authentication.
    private static StringContent Body(object value) =>
        new(JsonSerializer.Serialize(value, Json), Encoding.UTF8, "application/json");

    private static void Identify(HttpRequestMessage request, string deviceId, string? userId = null) =>
        request.Headers.Add("Authorization", Identification(deviceId, userId));

    private HttpRequestMessage Request(HttpMethod method, string path, object? payload = null)
    {
        var request = new HttpRequestMessage(method, Endpoints.Relative(_root, path));
        Identify(request, _deviceId, Server.UserId);
        request.Headers.Add("X-Emby-Token", Server.Secret);
        if (payload != null) request.Content = Body(payload);
        return request;
    }

    private Task<T> GetAsync<T>(string path, CancellationToken ct) => FetchAsync<T>(HttpMethod.Get, path, null, ct);

    private async Task<T> FetchAsync<T>(HttpMethod method, string path, object? payload, CancellationToken ct)
    {
        await EnsureVerifiedAsync(ct).ConfigureAwait(false);
        using var request = Request(method, path, payload);
        return await ReadAsync<T>(_http, request, ct).ConfigureAwait(false);
    }

    private async Task SendAsync(HttpMethod method, string path, object? payload, CancellationToken ct)
    {
        await EnsureVerifiedAsync(ct).ConfigureAwait(false);
        using var request = Request(method, path, payload);
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        ServiceException.Check(response);
    }

    private static async Task<T> ReadAsync<T>(HttpClient http, HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden &&
            request.RequestUri?.AbsolutePath.EndsWith("/AuthenticateByName", StringComparison.Ordinal) == true)
        {
            string reason = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            string type = response.Content.Headers.ContentType?.MediaType ?? "unknown";
            string failure = LoginFailure(reason);
            throw new ServiceException($"{failure}  (HTTP {(int)response.StatusCode}, {type})", response.StatusCode);
        }
        ServiceException.Check(response);
        return await response.Content.ReadFromJsonAsync<T>(Json, ct).ConfigureAwait(false)
            ?? throw new ServiceException("服务器返回了空数据。");
    }

    private static string LoginFailure(string message)
    {
        if (System.Text.RegularExpressions.Regex.IsMatch(message, @"(?i)\blocked\b")) return "账号暂时锁定，请联系管理员。";
        if (message.Contains("disabled", StringComparison.OrdinalIgnoreCase)) return "此账号已停用，请联系管理员。";
        if (message.Contains("client", StringComparison.OrdinalIgnoreCase) || message.Contains("客户端"))
            return "服务器限制了此客户端，请确认第三方应用的访问权限。";
        if (message.Contains("device", StringComparison.OrdinalIgnoreCase) || message.Contains("设备"))
            return "服务器未允许此设备，请确认设备授权和数量限制。";
        if (message.Contains("password", StringComparison.OrdinalIgnoreCase) || message.Contains("密码"))
            return "服务器未接受账号或密码，请检查输入。";
        return "服务器拒绝登录，请检查账号信息和客户端权限。";
    }

    private sealed record ServerInfo(string Id, string? ServerName);
    private sealed record Authentication(string? AccessToken, string? ServerId, Identity? User);
    private sealed record Identity(string Id, string? Name);
}
