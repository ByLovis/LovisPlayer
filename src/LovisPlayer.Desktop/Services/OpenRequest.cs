namespace LovisPlayer.Desktop.Services;

/// <summary>Shared interpretation of shell arguments, file picker selection and drag-and-drop.</summary>
internal sealed record OpenRequest
{
    public string? Folder { get; init; }
    public string? Playlist { get; init; }
    public IReadOnlyList<PlayItem> Items { get; init; } = [];
    public IReadOnlyList<string> Subtitles { get; init; } = [];

    internal static string[] CommandLine(IEnumerable<string> args) =>
        Clean(args).Select(value =>
        {
            if (FileLibrary.IsStream(value)) return value;
            if (value.Contains("://", StringComparison.Ordinal) || value.Any(char.IsControl) ||
                value.StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException("请使用本地文件路径或不含账号密码的有效媒体链接。");
            return Path.GetFullPath(value);
        }).ToArray();

    private static IEnumerable<string> Clean(IEnumerable<string> paths) =>
        paths.Select(s => s.Trim().Trim('"')).Where(s => s.Length > 0);

    internal static async Task<OpenRequest> ParseAsync(IEnumerable<string> paths, CancellationToken ct,
        bool rememberStream = false)
    {
        ct.ThrowIfCancellationRequested();
        var list = Clean(paths).ToArray();
        if (list.Any(s => !FileLibrary.IsStream(s) && (!Path.IsPathFullyQualified(s) || s.Any(char.IsControl))))
            throw new ArgumentException("队列中包含无效路径。");

        var files = list.Where(p => !IsLocalMetadata(p)).ToArray();
        var subs = files.Where(FileLibrary.IsSubtitle).ToArray();
        var media = files.Where(p => !FileLibrary.IsSubtitle(p)).ToArray();
        if (media.Length == 0 && subs.Length == 0 && list.Length != 0)
            throw new ArgumentException("不支持打开本地 XML 或 JSON 文件。请在弹幕菜单通过 danmu_api 搜索。");
        if (media.Length > 0)
        {
            string first = media[0];
            bool remote = FileLibrary.IsStream(first);
            if (!remote && await Task.Run(() => IsFolder(first), ct).WaitAsync(ct))
                return new() { Folder = first };
            if (FileLibrary.IsPlaylist(first) && !(remote &&
                new Uri(first).AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)))
                return new() { Playlist = first };
        }
        var items = media.Select(path => PlayItem.Direct(path, rememberStream)).ToArray();
        if (items.Length == 1) items[0] = items[0] with { Subtitles = subs };
        return new() { Items = items, Subtitles = subs };
    }

    private static bool IsFolder(string path) =>
        Directory.Exists(path) && !File.Exists(Path.Combine(path, "BDMV", "index.bdmv")) &&
        !File.Exists(Path.Combine(path, "VIDEO_TS", "VIDEO_TS.IFO")) &&
        !File.Exists(Path.Combine(path, "index.bdmv")) && !File.Exists(Path.Combine(path, "VIDEO_TS.IFO"));

    internal static bool IsLocalMetadata(string path)
    {
        if (FileLibrary.IsStream(path)) return false;
        // Win32 can resolve a trailing dot/space or an unnamed NTFS stream back to the same file.
        var name = Path.GetFileName(path.AsSpan());
        int stream = name.IndexOf(':');
        if (stream >= 0) name = name[..stream];
        name = name.TrimEnd(" .");
        return name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
    }
}
