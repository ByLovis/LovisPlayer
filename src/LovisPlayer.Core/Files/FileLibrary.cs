using System.Collections.Frozen;
using System.Collections.ObjectModel;

namespace LovisPlayer.Core;

/// <summary>Path is a stable source-relative key. Resolve it at playback time, since signed links can expire.</summary>
public sealed class LibraryEntry
{
    public required string Path { get; init; }
    public required string Name { get; init; }
    public required string Title { get; init; }
    public bool IsFolder { get; init; }
    public bool IsPlaylist { get; init; }
    public bool IsDisc { get; init; }
    public bool IsImage { get; init; }
    public bool IsVideo { get; init; }
    public bool IsPlayable => !IsFolder && !IsPlaylist && !IsImage;
    public long? Size { get; init; }
    public DateTimeOffset? Modified { get; init; }
    public string? Poster { get; init; }
    public string? PosterPath { get; init; }
    public string? Nfo { get; init; }
    public string? Group { get; init; }
    public IReadOnlyList<string> Subtitles { get; init; } = [];
}

/// <summary>Headers apply only to the original origin. Never persist or log a resolved URL or header.</summary>
public sealed class FileResource(string address, IReadOnlyDictionary<string, string>? headers = null)
{
    public string Address { get; } = address;
    public IReadOnlyDictionary<string, string> Headers { get; } = headers ?? ReadOnlyDictionary<string, string>.Empty;
    internal Func<CancellationToken, Task<Uri>>? Renew { get; init; }
    public bool Transcoded { get; init; }
    public bool RequiresRelay => Renew != null || Headers.Count != 0;
}

/// <summary>One level at a time. No recursive scan and no per-video network calls while browsing.</summary>
public sealed partial class FileLibrary(HttpClient? http = null, Func<LibrarySource, Task>? credentialsChanged = null)
{
    private static readonly HttpClient Shared = Endpoints.Client();
    private readonly HttpClient _http = http ?? Shared;
    private const string VideoFiles =
        "3g2 3gp 3gpp 3dv amv asf avi av1 bdav divx dv f4v flv h264 h265 hevc ivf m1v m2p m2t m2ts m2v " +
        "m4v mk3d mkv mov mp4 mpe mpeg mpg mpv mts mxf ogm ogv qt rm rmvb ts vob webm wmv wtv";
    private static readonly FrozenSet<string> Videos = Extensions(VideoFiles);
    private static readonly FrozenSet<string> Media = Extensions(VideoFiles + " avs iso m3u8 mpd strm " +
        "aac ac3 aiff alac ape dts eac3 flac m4a mka mp2 mp3 oga ogg opus wav wma");
    private static readonly FrozenSet<string> Subs = Extensions("srt ass ssa vtt sub idx sup smi sami ttml dfxp lrc mpl usf");

    private static FrozenSet<string> Extensions(string names) =>
        names.Split(' ').Select(x => "." + x).ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static bool IsMedia(string path) => Media.GetAlternateLookup<ReadOnlySpan<char>>().Contains(Extension(path));
    public static bool IsVideoFile(string path) => Videos.GetAlternateLookup<ReadOnlySpan<char>>().Contains(Extension(path));
    public static bool IsSubtitle(string path) => Subs.GetAlternateLookup<ReadOnlySpan<char>>().Contains(Extension(path));
    // Both extensions can contain an ordinary playlist or an HLS manifest.
    // Reading the contents is deferred until the user opens the item.
    public static bool IsPlaylist(string path)
    {
        var extension = Extension(path);
        return extension.Equals(".m3u", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".m3u8", StringComparison.OrdinalIgnoreCase);
    }

    private static ReadOnlySpan<char> Extension(string path) => Path.GetExtension(
        path.Contains("://", StringComparison.Ordinal) && Uri.TryCreate(path, UriKind.Absolute, out var uri)
            ? uri.AbsolutePath.AsSpan() : path.AsSpan());

    public static bool IsStream(string address) =>
        !string.IsNullOrWhiteSpace(address) && !address.Any(char.IsControl) && !address.AsSpan().ContainsAny('\\', '|') &&
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Host != "" && uri.UserInfo == "" &&
        uri.Scheme is "http" or "https" or "ftp" or "ftps" or "rtsp" or "rtsps" or "rtmp" or "rtmps";

    public static string Parent(string path)
    {
        if (IsStream(path) || Path.IsPathFullyQualified(path)) return "/";
        path = LibraryPath.Normalize(path);
        int end = path.LastIndexOf('/');
        return end > 0 ? path[..end] : "/";
    }

    public static string DisplayPath(LibrarySource? source, string path) =>
        source?.Kind == SourceKind.PikPak ? PikPakSession.DisplayPath(path) : path;

    public async Task<IReadOnlyList<LibraryEntry>> BrowseAsync(
        LibrarySource source, string path = "/", CancellationToken ct = default, bool refresh = false)
    {
        ct.ThrowIfCancellationRequested();
        if (source.Kind == SourceKind.Playlist)
            return await Playlist.LoadAsync(_http, source, null, null, ct).ConfigureAwait(false);

        path = LibraryPath.Normalize(path);
        if (source.Kind != SourceKind.PikPak && IsPlaylist(path))
        {
            var target = await ResolveAsync(source, path, ct).ConfigureAwait(false);
            return await Playlist.LoadAsync(_http, source, target, path, ct).ConfigureAwait(false);
        }

        if (source.Kind == SourceKind.Folder)
            return await Task.Run(() => FileCatalog.Local(source, path, ct), ct).WaitAsync(ct).ConfigureAwait(false);

        List<FileNode> files = source.Kind switch
        {
            SourceKind.WebDav => await WebDav.ListAsync(_http, source, path, ct).ConfigureAwait(false),
            SourceKind.OpenList => await OpenList.ListAsync(_http, source, path, refresh, ct).ConfigureAwait(false),
            SourceKind.PikPak => await Drive(source).ListAsync(path, ct).ConfigureAwait(false),
            _ => throw new NotSupportedException("该来源不支持文件浏览。")
        };
        return await Task.Run(() => FileCatalog.Build(source, path, files, ct), ct).ConfigureAwait(false);
    }

    public async Task<FileResource> ResolveAsync(LibrarySource source, string path, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (source.Kind == SourceKind.PikPak)
            return await Drive(source).ResolveAsync(LibraryPath.Normalize(path), ct).ConfigureAwait(false);
        // Absolute stream URLs from playlist entries never inherit server credentials.
        FileResource resource;
        if (IsStream(path)) resource = new FileResource(new Uri(path).AbsoluteUri);
        else if (source.Kind == SourceKind.Playlist)
            resource = await Task.Run(() => Playlist.LocalResource(source, path), ct).WaitAsync(ct).ConfigureAwait(false);
        else
        {
            path = LibraryPath.Normalize(path);
            resource = source.Kind switch
            {
                SourceKind.Folder => await Task.Run(
                    () => new FileResource(LibraryPath.Local(source, path)), ct).WaitAsync(ct).ConfigureAwait(false),
                SourceKind.WebDav => WebDav.Resolve(source, path),
                SourceKind.OpenList => await OpenList.ResolveAsync(_http, source, path, ct).ConfigureAwait(false),
                _ => throw new NotSupportedException("无法解析此来源的播放地址。")
            };
        }
        if (Extension(path).Equals(".strm", StringComparison.OrdinalIgnoreCase))
            resource = await ResolveStreamFileAsync(resource, ct).ConfigureAwait(false);
        if (source.Kind == SourceKind.OpenList && SourceLinks.ContainsToken(new Uri(resource.Address), source.Secret))
            throw new InvalidDataException("播放地址包含了网关访问令牌。");
        return resource;
    }

    /// <summary>Accept a plain Kodi .strm URL only. Never run plug-ins or copy credentials to its target.</summary>
    public async Task<FileResource> ResolveStreamFileAsync(FileResource resource, CancellationToken ct = default)
    {
        var data = await ReadFileAsync(resource, 64 * 1024, ct).ConfigureAwait(false);
        using var reader = new StringReader(Playlist.Decode(data));
        while (reader.ReadLine() is { } raw)
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (!IsStream(line)) break;
            var address = new Uri(line);
            if (SourceLinks.ContainsCredentials(address, resource.Headers))
                throw new InvalidDataException("STRM 地址包含了原服务器的访问凭据。");
            return new FileResource(address.AbsoluteUri);
        }
        throw new InvalidDataException("STRM 文件需要包含直接播放的网络地址，暂不支持插件和自定义请求头。");
    }

    /// <summary>Bounded read for artwork, subtitles and other sidecars. Never use it for a movie.</summary>
    public async Task<byte[]> ReadFileAsync(FileResource resource, int limitBytes, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limitBytes);
        ct.ThrowIfCancellationRequested();
        var (data, _) = await FileTransport.ReadAsync(_http, resource, limitBytes, ct).ConfigureAwait(false);
        return data;
    }

    /// <summary>Read optional Kodi metadata only on demand. Does not follow external links in the document.</summary>
    public async Task<MediaItem?> ReadMetadataAsync(LibrarySource source, LibraryEntry entry, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (entry.Nfo is null) return null;
        var target = await ResolveAsync(source, entry.Nfo, ct).ConfigureAwait(false);
        var data = await ReadFileAsync(target, 2 * 1024 * 1024, ct).ConfigureAwait(false);
        return await Task.Run(() => KodiMetadata.Parse(entry.Path, data), ct).ConfigureAwait(false);
    }
}
