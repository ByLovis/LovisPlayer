using System.Text;

namespace LovisPlayer.Core;

internal static class Playlist
{
    public static async Task<IReadOnlyList<LibraryEntry>> LoadAsync(HttpClient http, LibrarySource source,
        FileResource? target, string? key, CancellationToken ct)
    {
        target ??= new FileResource(Path.IsPathFullyQualified(source.Address) ?
            LibraryPath.LocalRoot(source.Address) : source.Address);
        var (bytes, origin) = await FileTransport.ReadAsync(http, target, 8 * 1024 * 1024, ct).ConfigureAwait(false);
        return await Task.Run(() => Parse(source, key, origin, target.Headers, bytes, ct), ct).ConfigureAwait(false);
    }

    private static List<LibraryEntry> Parse(LibrarySource source, string? key, Uri? origin,
        IReadOnlyDictionary<string, string> headers, byte[] bytes, CancellationToken ct)
    {
        string text = Decode(bytes);
        if (text.Contains('\0') || text.AsSpan().TrimStart().StartsWith("<"))
            throw new InvalidDataException("服务器返回的内容不是 M3U 播放列表。");

        bool SafeLink(string link)
        {
            if (headers.Count == 0 && source.Kind != SourceKind.OpenList) return true;
            if (!FileLibrary.IsStream(link)) return true;
            var address = new Uri(link);
            return !SourceLinks.ContainsCredentials(address, headers) &&
                (source.Kind != SourceKind.OpenList || !SourceLinks.ContainsToken(address, source.Secret));
        }

        var result = new List<LibraryEntry>();
        string? title = null, group = null, logo = null;
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } raw)
        {
            ct.ThrowIfCancellationRequested();
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("#EXT-X-TARGETDURATION:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("#EXT-X-I-FRAME-STREAM-INF:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.OrdinalIgnoreCase))
            {
                // An HLS manifest describes one stream. Never enqueue its segments as separate episodes.
                var path = key ?? source.Address;
                string file = Name(path);
                return [new LibraryEntry { Path = path, Name = file, Title = source.Name == "" || key != null ? file : source.Name }];
            }
            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                int end = Comma(line);
                var tags = end > 0 ? line[..end] : line;
                title = end > 0 ? line[(end + 1)..].Trim() : null;
                if (string.IsNullOrEmpty(title)) title = Attribute(tags, "tvg-name");
                group = Attribute(tags, "group-title");
                string? image = Attribute(tags, "tvg-logo");
                logo = image != null && FileLibrary.IsStream(image) && Endpoints.IsWeb(new Uri(image)) && SafeLink(image) ? image : null;
                continue;
            }
            if (line.StartsWith("#EXTGRP:", StringComparison.OrdinalIgnoreCase)) group = line[8..].Trim();
            if (line.StartsWith('#')) continue;
            string? item = Target(source, key, origin, line);
            if (item != null && SafeLink(item))
            {
                string name = Name(item);
                result.Add(new LibraryEntry
                {
                    Path = item,
                    Name = name,
                    Title = string.IsNullOrWhiteSpace(title) ? name : title,
                    Group = group,
                    Poster = logo,
                    IsDisc = name.EndsWith(".iso", StringComparison.OrdinalIgnoreCase)
                });
                if (result.Count > 50_000) throw new InvalidDataException("播放列表超过 50,000 个条目。");
            }
            title = group = logo = null;
        }
        if (result.Count == 0) throw new InvalidDataException("未找到可播放的条目，请检查 M3U 文件和链接。");
        return result;
    }

    public static string Decode(byte[] bytes)
    {
        if (bytes.AsSpan().StartsWith(Encoding.Unicode.Preamble)) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.AsSpan().StartsWith(Encoding.BigEndianUnicode.Preamble)) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        try { return new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException)
        {
            // Many Chinese legacy M3U files are GBK. Do not change the app's global code page provider.
            var gb = CodePagesEncodingProvider.Instance.GetEncoding(54936);
            if (gb == null) throw new InvalidDataException("无法识别播放列表编码，请另存为 UTF-8。");
            return gb.GetString(bytes);
        }
    }

    private static int Comma(string line)
    {
        bool quoted = false;
        for (int i = 8; i < line.Length; i++)
        {
            if (line[i] == '"') quoted = !quoted;
            else if (!quoted && line[i] == ',') return i;
        }
        return -1;
    }

    private static string? Attribute(string tags, string key)
    {
        int start = tags.IndexOf(key + "=\"", StringComparison.OrdinalIgnoreCase);
        if (start < 0) return null;
        start += key.Length + 2;
        int end = tags.IndexOf('"', start);
        return end > start ? tags[start..end] : null;
    }

    private static string Name(string path)
    {
        if (!FileLibrary.IsStream(path)) return Path.GetFileName(path);
        var uri = new Uri(path);
        string name = Uri.UnescapeDataString(Path.GetFileName(uri.AbsolutePath));
        return LibraryPath.ValidName(name) ? name : uri.Host;
    }

    private static string? Target(LibrarySource source, string? key, Uri? origin, string value)
    {
        if (FileLibrary.IsStream(value)) return value;
        if (value.Any(char.IsControl) || value.Length > 32767 || value.Contains('|')) return null;
        if (origin != null)
        {
            if (value.Contains('\\') || value.Contains(':') && !value.Contains('?')) return null;
            if (key == null)
            {
                // Relative references in a remote playlist are relative to its final HTTP URL, never to disk.
                return LibraryPath.TryWeb(origin, value, out var web) ? web.AbsoluteUri : null;
            }
            // The signed URL behind OpenList can be a one-use object. Resolve siblings by the library path.
            if (value.StartsWith("//", StringComparison.Ordinal) || value.Contains('?') || value.Contains('#')) return null;
            var parts = value.StartsWith('/') ? [] :
                FileLibrary.Parent(key).Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
            foreach (string component in value.TrimStart('/').Split('/'))
            {
                string part = Uri.UnescapeDataString(component);
                if (part == ".") continue;
                if (part == "..")
                {
                    if (parts.Count == 0) return null;
                    parts.RemoveAt(parts.Count - 1);
                }
                else if (LibraryPath.ValidName(part)) parts.Add(part);
                else return null;
            }
            string relative = "/" + string.Join('/', parts);
            return FileLibrary.IsMedia(relative) ? relative : null;
        }

        try
        {
            if (!FileLibrary.IsMedia(value) || value.Contains("://", StringComparison.Ordinal)) return null;
            if (key == null) return LocalResource(source, value).Address;
            string root = LibraryPath.LocalRoot(source.Address);
            string folder = Path.Combine(root, FileLibrary.Parent(key).TrimStart('/'));
            string file = Path.GetFullPath(value, folder);
            string relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (Path.IsPathFullyQualified(relative)) return null;
            return LibraryPath.Normalize("/" + relative);
        }
        catch (Exception e) when (e is IOException or ArgumentException or InvalidDataException or NotSupportedException)
        {
            return null;
        }
    }

    public static FileResource LocalResource(LibrarySource source, string path)
    {
        // A standalone HLS subscription plays its own .m3u file. Do not extend this exception to
        // arbitrary .m3u references in an ordinary local playlist.
        bool ownManifest = FileLibrary.IsPlaylist(path) && string.Equals(source.Address, path, StringComparison.OrdinalIgnoreCase);
        if (!Path.IsPathFullyQualified(source.Address) || (!ownManifest && !FileLibrary.IsMedia(path)) ||
            path.Contains("://", StringComparison.Ordinal))
            throw new InvalidDataException("播放列表仅支持已知媒体文件或可播放的网络地址。");
        string root = Path.GetDirectoryName(LibraryPath.LocalRoot(source.Address))!;
        string file = LibraryPath.LocalRoot(Path.GetFullPath(path, root));
        if (file.StartsWith(@"\\", StringComparison.Ordinal) &&
            !string.Equals(Path.GetPathRoot(root), Path.GetPathRoot(file), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("列表不能自动打开其他 Windows 共享。");
        return new FileResource(file);
    }
}
