using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;

namespace LovisPlayer.Core;

public sealed record DanmuProgram(long Id, string Title, string Description, int? Episodes)
{
    public int? Season { get; init; }
    internal DanmuTitle Info { get; } = DanmuTitle.Parse(Title, service: true);
}

public sealed record DanmuEpisode(long Id, string Title, string EpisodeTitle, int? Number)
{
    public string Label => Format.Join(Title, EpisodeTitle);
    public int? DisplayNumber => Info.Episode ?? Number;
    public int? Season { get; init; }
    internal long? ProgramId { get; init; }
    internal bool Movie { get; init; }
    internal DanmuTitle? Series { get; init; }
    internal DanmuTitle Info { get; } = DanmuTitle.Parse(EpisodeTitle, service: true, episode: true);
}

/// <summary>Client for huangxd-/danmu_api. Only user-supplied roots are contacted, never links in results.</summary>
public sealed class DanmuApi(HttpClient http, string address)
{
    private readonly Uri _root = ServiceRoot(address);
    private const int IndexLimit = 4 * 1024 * 1024;
    private const int ProgramLimit = 500, EpisodeLimit = 10_000;

    /// <summary>Never include the URL, path token, request data or upstream response in a user-visible error.</summary>
    public static string DescribeError(Exception ex) => ex switch
    {
        OperationCanceledException or TimeoutException => "弹幕请求超时，请稍后重试。",
        ServiceException { Unauthorized: true } => "弹幕服务拒绝访问，请检查地址中的令牌。",
        ServiceException { Status: System.Net.HttpStatusCode.NotFound } => "找不到弹幕接口，请检查服务根地址与令牌。",
        ServiceException { Status: System.Net.HttpStatusCode.TooManyRequests } => "弹幕请求过于频繁，请稍后重试。",
        ServiceException { Status: >= System.Net.HttpStatusCode.MultipleChoices and < System.Net.HttpStatusCode.BadRequest }
            => "弹幕服务要求重定向，请配置最终地址。",
        ServiceException { Status: { } status } => $"弹幕服务暂时不可用 (HTTP {(int)status})。",
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => "无法验证弹幕服务的证书。",
        HttpRequestException => "无法连接弹幕服务，请检查网络和服务地址。",
        ArgumentException => "请检查服务地址，并只用片名或剧名搜索。",
        InvalidDataException or JsonException or System.Xml.XmlException => "弹幕响应无效或超出限制，请检查服务地址与令牌。",
        _ => "弹幕加载失败，请稍后重试。"
    };

    public const int MaxSources = 8;

    public static string[] NormalizeAddresses(IEnumerable<string> addresses)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var address in addresses)
        {
            if (string.IsNullOrWhiteSpace(address)) continue;
            // Normalize the scheme, host, port and suffix. A path token remains case-sensitive.
            var root = ServiceRoot(address).AbsoluteUri;
            if (!seen.Add(root)) continue;
            if (result.Count >= MaxSources)
                throw new ArgumentException($"最多可添加 {MaxSources} 个弹幕服务。");
            result.Add(address.Trim());
        }
        return result.ToArray();
    }

    public static Uri ServiceRoot(string address)
    {
        address = address.Trim();
        if (address.Length is 0 or > 4096 || address.Any(char.IsControl) || address.IndexOfAny(['\\', '?', '#', '{', '}']) != -1 ||
            !Uri.TryCreate(address, UriKind.Absolute, out var uri) || !Endpoints.IsWeb(uri) || uri.UserInfo.Length != 0)
            throw new ArgumentException("请输入 danmu_api 的 HTTP(S) 地址。令牌应放在路径中，请去掉查询参数和片段。");
        var path = uri.AbsolutePath.TrimEnd('/');
        // The service token and any reverse proxy prefix are part of the path.
        if (!path.EndsWith("/api/v2", StringComparison.OrdinalIgnoreCase)) path += "/api/v2";
        return new Uri(uri.GetLeftPart(UriPartial.Authority) + path + "/");
    }

    public Task<DanmuEpisode?> MatchAsync(string matchName, CancellationToken ct = default)
    {
        DanmuQuery.Validate(matchName);
        return DanmuQuery.FromFileTitle(matchName) is { } query
            ? MatchAsync(query, ct) : Task.FromResult<DanmuEpisode?>(null);
    }

    public async Task<DanmuEpisode?> MatchAsync(DanmuQuery query, CancellationToken ct = default)
    {
        DanmuQuery.Validate(query.MatchName);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_root, "match"))
        {
            Content = JsonContent.Create(new { fileName = query.MatchName, matchMode = "fileNameOnly" })
        };
        var matches = await ReadIndexAsync<DanmuEpisode[]>(request, root =>
        {
            if (Field(root, "isMatched").ValueKind == JsonValueKind.False) return [];
            var entries = Array(root, "matches");
            if (entries.GetArrayLength() > 100) return [];
            return entries.EnumerateArray().Select(entry => Episode(entry, Text(entry, "animeTitle")))
                .OfType<DanmuEpisode>().ToArray();
        }, ct).ConfigureAwait(false);

        // Movies and ordinary names have no independent episode evidence. Never choose among suggestions.
        if (!query.HasEpisode)
        {
            if (matches.Length != 1) return null;
            var single = matches[0];
            // A title-only service can choose a remake even for an explicit
            // movie year. Reject the mismatch before fetching any comments.
            if (DanmuTitle.Parse(query.MatchName, service: true).Year is int year &&
                (DanmuTitle.Parse(single.Title, service: true).Year is int filmYear && filmYear != year ||
                    single.Info.Year is int itemYear && itemYear != year)) return null;
            return single;
        }
        ct.ThrowIfCancellationRequested();
        var verified = matches.Where(query.Matches).DistinctBy(item => item.Id).ToArray();
        if (verified.Length > 0)
            return verified.Length == 1 || SameEdition(verified.Select(x => x.Series ?? DanmuTitle.Parse(x.Title, true)))
                ? verified[0] : null;

        // One search and one detail request at most. A correct show ID with a wrong episode bypasses search.
        var choices = matches.Where(x => x.ProgramId.HasValue && !x.Movie)
            .Select(x => new DanmuProgram(x.ProgramId!.Value, x.Title, "", null) { Season = x.Season })
            .Where(query.Matches).DistinctBy(x => x.Id).ToArray();
        if (choices.Length == 0)
        {
            var results = await SearchAsync(query.Title, ct).ConfigureAwait(false);
            if (results.Count >= ProgramLimit) return null; // truncated results cannot establish uniqueness
            choices = results.Where(query.Matches).DistinctBy(x => x.Id).ToArray();
            if (choices.Length == 0 && query.Season is > 1)
            {
                // A single all-seasons catalog may put the season only in its episode titles.
                var collections = results.Where(x => x.Season == null && x.Info.Season == null && query.SameShow(x))
                    .DistinctBy(x => x.Id).Take(2).ToArray();
                if (collections.Length == 1) choices = collections;
            }
        }
        if (choices.Length == 0 || (choices.Length > 1 &&
            (!SameEdition(choices.Select(x => x.Info)) ||
             choices.Select(x => x.Episodes).Where(n => n != null).Distinct().Skip(1).Any()))) return null;

        var episodes = await EpisodesAsync(choices[0], ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (episodes.Count >= EpisodeLimit) return null;
        var exact = episodes.Where(query.Matches).DistinctBy(x => x.Id).Take(2).ToArray();
        return exact.Length == 1 ? exact[0] : null;
    }

    // The same edition on several providers retains the server's ranking. Unknown years,
    // conflicting release dates or alternate cuts on a single provider need manual selection.
    private static bool SameEdition(IEnumerable<DanmuTitle> titles)
    {
        int? year = null;
        var providers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var title in titles)
        {
            if (title.Year == null || (year != null && year != title.Year) || title.Source.Length == 0 ||
                !providers.Add(title.Source)) return false;
            year = title.Year;
        }
        return true;
    }

    public async Task<IReadOnlyList<DanmuProgram>> SearchAsync(string keyword, CancellationToken ct = default)
    {
        keyword = keyword.Trim();
        DanmuQuery.Validate(keyword);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_root, "search/anime?keyword=" + Endpoints.Escape(keyword)));
        return await ReadIndexAsync(request, root =>
        {
            var entries = Array(root, "animes");
            var results = new List<DanmuProgram>();
            foreach (var entry in entries.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                if (Id(entry, "animeId") is not { } id || Text(entry, "animeTitle") is not { Length: > 0 } title) continue;
                results.Add(new(id, title, Text(entry, "typeDescription"), Number(entry, "episodeCount"))
                {
                    Season = Ordinal(entry, "seasonNumber") ?? Ordinal(entry, "season")
                });
                if (results.Count >= ProgramLimit) break;
            }
            return results;
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DanmuEpisode>> EpisodesAsync(DanmuProgram program, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_root, "bangumi/" + Key(program.Id)));
        return await ReadIndexAsync(request, root =>
        {
            var show = Field(root, "bangumi");
            var entries = Array(show, "episodes");
            var title = Text(show, "animeTitle") is { Length: > 0 } value ? value : program.Title;
            var series = title == program.Title ? program.Info : DanmuTitle.Parse(title, service: true);
            var season = Ordinal(show, "seasonNumber") ?? Ordinal(show, "season") ?? program.Season;
            var results = new List<DanmuEpisode>();
            if (program.Info.Year != null && series.Year != null && program.Info.Year != series.Year) return results;
            foreach (var entry in entries.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                if (Episode(entry, title, series, season) is { } ep) results.Add(ep);
                if (results.Count >= EpisodeLimit) break;
            }
            return results;
        }, ct).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<DanmakuComment>> CommentsAsync(DanmuEpisode episode, CancellationToken ct = default) =>
        DanmakuLoader.DownloadAsync(http, new Uri(_root, $"comment/{Key(episode.Id)}?format=json"), ct);

    private Task<T> ReadIndexAsync<T>(HttpRequestMessage request, Func<JsonElement, T> parse, CancellationToken ct) =>
        DanmakuLoader.RequestAsync(http, request, IndexLimit, (bytes, length, token) =>
        {
            token.ThrowIfCancellationRequested();
            int start = bytes.AsSpan(0, length).StartsWith(System.Text.Encoding.UTF8.Preamble) ? 3 : 0;
            using var doc = JsonDocument.Parse(bytes.AsMemory(start, length - start), new JsonDocumentOptions { MaxDepth = 24 });
            var root = doc.RootElement;
            if (Field(root, "success").ValueKind == JsonValueKind.False || Number(root, "errorCode") > 0)
                throw new InvalidDataException("弹幕服务未能完成请求，请检查地址与令牌。");
            return parse(root);
        }, ct);

    private static string Key(long id) => id > 0 ? id.ToString(CultureInfo.InvariantCulture)
        : throw new InvalidDataException("弹幕条目编号无效。");

    private static DanmuEpisode? Episode(JsonElement item, string title, DanmuTitle? series = null, int? season = null) =>
        Id(item, "episodeId") is { } id ? new(id, title, Text(item, "episodeTitle"), Ordinal(item, "episodeNumber"))
        {
            ProgramId = Id(item, "animeId"),
            Movie = DanmuTitle.IsMovie(Text(item, "typeDescription")),
            Series = series,
            Season = Ordinal(item, "seasonNumber") ?? Ordinal(item, "season") ?? season
        }
        : null;

    private static int? Ordinal(JsonElement item, string key)
    {
        var field = Field(item, key);
        if (field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out int n)) return n;
        return field.ValueKind == JsonValueKind.String ? DanmuTitle.ReadNumber(Text(item, key).Trim()) : null;
    }

    private static JsonElement Field(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) ? value : default;

    private static JsonElement Array(JsonElement item, string key) =>
        Field(item, key) is { ValueKind: JsonValueKind.Array } values ? values :
            throw new InvalidDataException("未收到 danmu_api 的作品或剧集列表，请确认服务地址。");

    private static long? Id(JsonElement item, string key)
    {
        var value = Field(item, key);
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long n) && n > 0) return n;
        return value.ValueKind == JsonValueKind.String &&
            long.TryParse(Decode(value), NumberStyles.None, CultureInfo.InvariantCulture, out n) && n > 0 ? n : null;
    }

    private static int? Number(JsonElement item, string key)
    {
        var id = Id(item, key);
        return id is > 0 and <= int.MaxValue ? (int)id.Value : null;
    }

    private static string? Decode(JsonElement value)
    {
        // JsonDocument defers surrogate-pair validation until GetString().
        try { return value.GetString(); }
        catch (InvalidOperationException ex) { throw new InvalidDataException("弹幕索引中包含无效字符。", ex); }
    }

    private static string Text(JsonElement item, string key)
    {
        var value = Field(item, key);
        if (value.ValueKind != JsonValueKind.String || Decode(value) is not { Length: > 0 and <= 512 } text ||
            text.Any(char.IsControl) || text.Contains("://", StringComparison.Ordinal)) return "";
        return text.Trim();
    }
}
