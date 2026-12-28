using System.Globalization;
using System.Text.Json;
using static LovisPlayer.Core.PikPakOAuth;

namespace LovisPlayer.Core;

public sealed partial class FileLibrary
{
    public static string PikPakFileId(string path) => PikPakSession.Id(LibraryPath.Normalize(path));

    // Called lazily for visible tiles. Listing folders never starts per-item requests.
    public Task<FileResource?> PikPakThumbnailAsync(LibrarySource source, string path, CancellationToken ct = default)
    {
        if (source.Kind != SourceKind.PikPak) throw new ArgumentException("请选择 PikPak 媒体源。");
        return Drive(source).ThumbnailAsync(LibraryPath.Normalize(path), ct);
    }
}

internal sealed partial class PikPakSession
{
    // Each path segment carries the provider ID separately from the display name. This preserves parent
    // navigation, duplicate names and local history across restarts, without saving a CDN URL or a lookup table.
    internal static string DisplayPath(string path) =>
        string.Join('/', path.Split('/').Select(part => part[(part.IndexOf(':') + 1)..]));

    internal static string Id(string path)
    {
        string segment = path[(path.LastIndexOf('/') + 1)..];
        int separator = segment.IndexOf(':');
        if (separator > 0 && separator + 1 < segment.Length)
        {
            string id = Uri.UnescapeDataString(segment[..separator]);
            if (ValidId(id)) return id;
        }
        throw new InvalidDataException("PikPak 文件标识无效，请刷新目录。");
    }

    private static bool ValidId(string? id) =>
        id is { Length: > 0 and <= 512 } and not ("." or "..") && !id.Any(char.IsWhiteSpace) &&
        !id.Any(char.IsControl) && !id.AsSpan().ContainsAny('/', '\\');

    public async Task<List<FileNode>> ListAsync(string path, CancellationToken ct)
    {
        string? parent = path == "/" ? null : Id(path);
        var pages = new HashSet<string>(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var nodes = new List<FileNode>();
        string? cursor = null;
        for (int page = 0; page < 500; page++)
        {
            string query = Endpoints.Query(("parent_id", parent), ("trashed", "false"), ("limit", "500"), ("page_token", cursor));
            using var result = await GetAsync("files?" + query, ct).ConfigureAwait(false);
            var root = result.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("items", out var items) ||
                items.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null))
                throw new InvalidDataException("PikPak 没有返回文件列表。");
            if (items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                {
                    ct.ThrowIfCancellationRequested();
                    string? id = Text(item, "id");
                    string? name = Text(item, "name");
                    string? kind = Text(item, "kind");
                    if (id == null || !ValidId(id) || name == null || !LibraryPath.ValidName(name) ||
                        kind is not ("drive#file" or "drive#folder" or "file" or "folder") ||
                        item.TryGetProperty("trashed", out var deleted) && deleted.ValueKind == JsonValueKind.True ||
                        !ids.Add(id)) continue;

                    bool folder = kind is "drive#folder" or "folder";
                    // Do not treat a playlist, disc image or STRM uploaded to a drive as a set of remote requests.
                    if (!folder && (FileLibrary.IsPlaylist(name) ||
                        Path.GetExtension(name).ToLowerInvariant() is ".iso" or ".strm" or ".mpd" or ".avs")) continue;
                    string? mime = Text(item, "mime_type")?.Split(';', 2)[0].Trim().ToLowerInvariant();
                    string? category = Text(item, "file_category");
                    bool video = !folder && (FileLibrary.IsVideoFile(name) || mime?.StartsWith("video/", StringComparison.Ordinal) == true ||
                        string.Equals(category, "VIDEO", StringComparison.OrdinalIgnoreCase));
                    bool image = !folder && !video && (IsPicture(name, mime) ||
                        string.Equals(category, "IMAGE", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(Path.GetExtension(name)) &&
                        mime is null or "" or "application/octet-stream");
                    long? size = !folder && item.TryGetProperty("size", out var length) &&
                        long.TryParse(length.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out long bytes) ? bytes : null;
                    DateTimeOffset? modified = DateTimeOffset.TryParse(Text(item, "modified_time"), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out var stamp) ? stamp : null;
                    var thumb = folder ? null : Thumbnail(item)?.AbsoluteUri;
                    nodes.Add(new(name, folder, size, modified, thumb, Segment: Endpoints.Escape(id) + ":" + name,
                        Video: video, Image: image));
                }
            }
            cursor = Text(root, "next_page_token");
            if (string.IsNullOrEmpty(cursor)) return nodes;
            if (cursor.Length > 8192 || !pages.Add(cursor)) throw new InvalidDataException("PikPak 分页异常，请刷新目录。");
        }
        throw new InvalidDataException("PikPak 目录分页过多，请按子目录划分媒体。");
    }

    private static bool IsPicture(string name, string? mime) =>
        Path.GetExtension(name).ToLowerInvariant() is ".jpg" or ".jpeg" or ".jpe" or ".jfif" or ".png" or ".webp" or
            ".bmp" or ".gif" or ".tif" or ".tiff" or ".avif" or ".heic" or ".heif" ||
        mime is "image/jpeg" or "image/png" or "image/webp" or "image/bmp" or "image/gif" or "image/tiff" or
            "image/avif" or "image/heic" or "image/heif";

    private Uri? Thumbnail(JsonElement file)
    {
        if (ThumbnailUri(Text(file, "thumbnail_link")) is { } thumbnail) return thumbnail;
        if (file.TryGetProperty("medias", out var medias) && medias.ValueKind == JsonValueKind.Array)
            foreach (var media in medias.EnumerateArray())
                if (ThumbnailUri(Text(media, "thumbnail_link")) is { } image) return image;
        return null;
    }

    private Uri? ThumbnailUri(string? value) =>
        ContentUri(value?.StartsWith("//", StringComparison.Ordinal) == true ? "https:" + value : value);

    public async Task<FileResource?> ThumbnailAsync(string path, CancellationToken ct)
    {
        string id = Id(path);
        using var document = await GetAsync("files/" + Endpoints.Escape(id) + "?usage=BASE", ct).ConfigureAwait(false);
        var file = document.RootElement;
        if (file.ValueKind != JsonValueKind.Object || Text(file, "id") != id ||
            file.TryGetProperty("trashed", out var trash) && trash.ValueKind == JsonValueKind.True) return null;
        return Thumbnail(file) is { } image ? new FileResource(image.AbsoluteUri) : null;
    }

    public async Task<FileResource> ResolveAsync(string path, CancellationToken ct)
    {
        string id = Id(path);
        var link = await LinkAsync(id, null, ct).ConfigureAwait(false);
        // Renewal must return the same representation. Never splice transcoded bytes into the original file.
        string rendition = link.Rendition;
        return new FileResource(link.Url.AbsoluteUri)
        {
            Transcoded = rendition != "content",
            Renew = async token => (await LinkAsync(id, rendition, token).ConfigureAwait(false)).Url
        };
    }

    private async Task<(Uri Url, string Rendition)> LinkAsync(string id, string? rendition, CancellationToken ct)
    {
        using var result = await GetAsync("files/" + Endpoints.Escape(id) + "/links", ct).ConfigureAwait(false);
        var root = result.RootElement;
        if (root.ValueKind != JsonValueKind.Object || Text(root, "file_id") is { } actual && actual != id ||
            !root.TryGetProperty("links", out var links) || links.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("PikPak 未返回有效的文件链接，请刷新目录。");

        (Uri Url, string Rendition)? media = null;
        foreach (var entry in links.EnumerateArray())
        {
            string? kind = Text(entry, "kind");
            if (kind is not ("content" or "media")) continue;
            string key = "content";
            if (kind == "media")
            {
                string? mediaId = Text(entry, "media_id");
                string? name = Text(entry, "name");
                if (!string.IsNullOrWhiteSpace(mediaId)) key = "media:" + mediaId;
                else if (!string.IsNullOrWhiteSpace(name)) key = "name:" + name;
                else if (rendition == null) key = "unknown";
                else continue; // An unlabelled transcode cannot be identified for a byte-range retry.
            }
            if (rendition != null && key != rendition || ContentUri(Text(entry, "url")) is not { } url) continue;
            if (kind == "content") return (url, key);
            media ??= (url, key);
        }
        return media ?? throw new InvalidDataException("PikPak 暂无可用的播放链接，请确认文件已就绪并重试。");
    }
}
