using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace LovisPlayer.Core;

internal static class OpenList
{
    private const int PageSize = 500;

    public static async Task<List<FileNode>> ListAsync(HttpClient http, LibrarySource source, string path, bool refresh, CancellationToken ct)
    {
        var root = LibraryPath.WebRoot(source);
        string folder = LibraryPath.WithRoot(source, path);
        var files = new List<FileNode>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        long received = 0;
        for (int page = 1; page <= 500; page++)
        {
            // Refresh once per directory. Invalidating again on subsequent pages can reorder or
            // duplicate rows and can cause a remote drive scan for every page.
            using var result = await ReadPageAsync(http, root, source.Secret, folder, page, refresh && page == 1, ct)
                .ConfigureAwait(false);
            var data = result.RootElement.GetProperty("data");
            long? total = Number(data, "total");
            if (!data.TryGetProperty("content", out var rows) || rows.ValueKind != JsonValueKind.Array)
            {
                if (total == 0) return files;
                throw new InvalidDataException("网关没有返回文件列表。");
            }
            int previous = names.Count;
            foreach (var item in rows.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                string? name = Text(item, "name");
                if (name == null || !LibraryPath.ValidName(name) || !names.Add(name)) continue;
                bool dir = item.TryGetProperty("is_dir", out var flag) && flag.ValueKind == JsonValueKind.True;
                string? thumb = LibraryPath.TryWeb(root, Text(item, "thumb"), out var image) &&
                    !SourceLinks.ContainsToken(image, source.Secret) ? image.AbsoluteUri : null;
                DateTimeOffset? date = DateTimeOffset.TryParse(Text(item, "modified"), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var modified) ? modified : null;
                long? size = Number(item, "size");
                files.Add(new FileNode(name, dir, !dir && size >= 0 ? size : null, date, thumb));
            }
            int count = rows.GetArrayLength();
            received += count;
            if (page > 1 && count > 0 && names.Count == previous)
                throw new InvalidDataException("网关分页没有返回新文件，请检查版本。");
            if (count == 0 || (total.HasValue ? received >= total : count < PageSize)) return files;
        }
        throw new InvalidDataException("单个目录分页过多，请按子目录划分媒体。");
    }

    private static async Task<JsonDocument> ReadPageAsync(HttpClient http, Uri root, string token, string path,
        int page, bool refresh, CancellationToken ct)
    {
        Task<JsonDocument> Fetch(bool force) => PostAsync(http, root, token, "list",
            new { path, password = "", page, per_page = PageSize, refresh = force }, ct);
        try { return await Fetch(refresh).ConfigureAwait(false); }
        catch (ServiceException e) when (refresh && e.Status is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden
            or HttpStatusCode.MethodNotAllowed or HttpStatusCode.UnprocessableEntity or HttpStatusCode.NotImplemented
            or HttpStatusCode.InternalServerError)
        {
            // Some gateways allow listing but deny or do not implement cache invalidation.
            // Retry an ordinary read once. Authentication, rate limits and cancellation never loop.
            ct.ThrowIfCancellationRequested();
            return await Fetch(false).ConfigureAwait(false);
        }
    }

    public static async Task<FileResource> ResolveAsync(HttpClient http, LibrarySource source, string path, CancellationToken ct)
    {
        var root = LibraryPath.WebRoot(source);
        string target = LibraryPath.WithRoot(source, path);
        using var result = await PostAsync(http, root, source.Secret, "get", new { path = target, password = "" }, ct)
            .ConfigureAwait(false);
        var data = result.RootElement.GetProperty("data");
        if (data.TryGetProperty("is_dir", out var dir) && dir.ValueKind == JsonValueKind.True)
            throw new InvalidDataException("所选项目是文件夹。");
        string? raw = Text(data, "raw_url");
        if (string.IsNullOrWhiteSpace(raw))
        {
            var sign = Text(data, "sign");
            raw = "d/" + LibraryPath.Encode(target) + (string.IsNullOrWhiteSpace(sign) ? "" : "?sign=" + Endpoints.Escape(sign));
        }
        // fs/get.header is display metadata, not HTTP headers. Tokens are for the API only.
        if (!LibraryPath.TryWeb(root, raw, out var url) || SourceLinks.ContainsToken(url, source.Secret))
            throw new InvalidDataException("网关没有返回可用的 HTTP(S) 直链。");
        return new FileResource(url.AbsoluteUri);
    }

    private static async Task<JsonDocument> PostAsync(HttpClient http, Uri root, string token, string action,
        object body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoints.Relative(root, "api/fs/" + action));
        if (!string.IsNullOrWhiteSpace(token))
        {
            if (token.Any(char.IsControl)) throw new ArgumentException("访问令牌格式无效。");
            request.Headers.TryAddWithoutValidation("Authorization", token.Trim());
        }
        request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        var buffer = await FileTransport.SendAsync(http, request, 8 * 1024 * 1024, ct).ConfigureAwait(false);
        var result = JsonDocument.Parse(buffer);
        var json = result.RootElement;
        long? code = Number(json, "code");
        if (code == 200 && json.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            return result;
        result.Dispose();
        throw code switch
        {
            401 => new ServiceException("网关要求登录，请检查访问令牌。", HttpStatusCode.Unauthorized),
            403 => new ServiceException("无权浏览此目录，请确认令牌权限与目录限制。", HttpStatusCode.Forbidden),
            404 => new ServiceException("网关找不到指定文件或目录。", HttpStatusCode.NotFound),
            _ => new ServiceException("网关返回异常，请确认 OpenList / AList 地址及挂载状态。",
                code is >= 400 and <= 599 ? (HttpStatusCode)code.Value : null)
        };
    }

    private static string? Text(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? Number(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
        long.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) ? n : null;
}
