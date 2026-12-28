using System.Globalization;

namespace LovisPlayer.Core;

internal sealed record FileNode(
    string Name, bool Folder, long? Size, DateTimeOffset? Modified, string? Thumb = null, bool Disc = false,
    string? Segment = null, bool Video = false, bool Image = false)
{
    // A drive may allow identically named files. Match sidecars by name but resolve them by ID.
    public string Under(string parent) => LibraryPath.Join(parent, Segment ?? Name);
}

internal static class FileCatalog
{
    private static readonly CompareInfo SortByName = CultureInfo.GetCultureInfo("zh-CN").CompareInfo;
    private static readonly string[] Covers = ["poster.jpg", "folder.jpg", "cover.jpg", "poster.png", "folder.png"];
    private static readonly string[] NfoFiles = ["tvshow.nfo", "movie.nfo"];
    private const int DirectoryLimit = 100_000;

    public static IReadOnlyList<LibraryEntry> Local(LibrarySource source, string path, CancellationToken ct)
    {
        string dir = LibraryPath.Local(source, path);
        var root = new DirectoryInfo(dir);
        var items = new List<FileNode>();
        // Larger enumeration buffers reduce round trips on high-latency Windows shares.
        var options = new EnumerationOptions
        {
            BufferSize = 64 * 1024,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
            IgnoreInaccessible = false
        };
        foreach (var item in root.EnumerateFileSystemInfos("*", options))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (!LibraryPath.ValidName(item.Name) || LibraryPath.IsLink(item))
                    continue;
                if (items.Count == DirectoryLimit)
                    throw new InvalidDataException("单个目录条目过多，请按子目录划分媒体。");
                items.Add(new FileNode(item.Name, item is DirectoryInfo,
                    item is FileInfo file ? file.Length : null, item.LastWriteTimeUtc));
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException)
            {
                // A disappearing file should not hide the rest of the directory.
            }
        }

        // Do not probe every subfolder on mapped drives, SMB shares or in very large directories.
        bool probe = items.Count <= 96 && !dir.StartsWith(@"\\", StringComparison.Ordinal) &&
            new DriveInfo(root.Root.FullName).DriveType == DriveType.Fixed;
        var marker = Marker(root.Name);
        bool disc = marker != null && items.Any(n => !n.Folder && n.Name.Equals(marker, StringComparison.OrdinalIgnoreCase));
        bool bluray = marker == "index.bdmv";
        // Opening VIDEO_TS itself must not queue the menu and title segments after the complete disc.
        if (disc) items.RemoveAll(n => !n.Folder && IsDiscSegment(n.Name, bluray));
        var result = Build(source, path, items, ct, dir, probe);
        if (disc)
        {
            result.Insert(0, new LibraryEntry
            {
                Path = path,
                Name = root.Name,
                Title = bluray ? "播放蓝光原盘" : "播放 DVD 原盘",
                IsDisc = true
            });
        }
        return result;
    }

    private static bool IsDiscSegment(string name, bool bluray)
    {
        // Filter only standard segment names beside a validated disc marker. A separately named
        // featurette, a loose VOB or an explicitly opened BDMV/STREAM directory remains playable.
        if (bluray)
            return name.Length == 10 && name.EndsWith(".m2ts", StringComparison.OrdinalIgnoreCase) &&
                !name.AsSpan(0, 5).ContainsAnyExceptInRange('0', '9');
        return name.Equals("VIDEO_TS.VOB", StringComparison.OrdinalIgnoreCase) ||
            name.Length == 12 && name.StartsWith("VTS_", StringComparison.OrdinalIgnoreCase) &&
            char.IsAsciiDigit(name[4]) && char.IsAsciiDigit(name[5]) && name[6] == '_' &&
            char.IsAsciiDigit(name[7]) && name.EndsWith(".vob", StringComparison.OrdinalIgnoreCase);
    }

    private static string? Marker(string directory) => directory.ToUpperInvariant() switch
    {
        "BDMV" => "index.bdmv",
        "VIDEO_TS" => "VIDEO_TS.IFO",
        _ => null
    };

    private static bool DiscDirectory(string folder, string name, bool probe)
    {
        if (Marker(name) is { } marker && File.Exists(Path.Combine(folder, marker))) return true;
        return probe && (File.Exists(Path.Combine(folder, "BDMV", "index.bdmv")) ||
            File.Exists(Path.Combine(folder, "VIDEO_TS", "VIDEO_TS.IFO")));
    }

    private static string? FindChild(string folder, string[] names)
    {
        foreach (var name in names)
        {
            var file = new FileInfo(Path.Combine(folder, name));
            if (file.Exists && !LibraryPath.IsLink(file)) return name;
        }
        return null;
    }

    public static List<LibraryEntry> Build(LibrarySource source, string path, List<FileNode> files,
        CancellationToken ct, string? dir = null, bool probe = false)
    {
        var visible = new List<DisplayItem>();
        var related = new Sidecars(path);
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (file.Image)
            {
                // A drive image can be opened on its own and also supply artwork for a movie.
                // It must not count as another movie when matching shared poster.jpg / movie.nfo.
                related.Add(file);
                visible.Add(new(file, file.Name, new Attachments()));
                continue;
            }
            if (!file.Folder && !file.Video && !FileLibrary.IsMedia(file.Name) && !FileLibrary.IsPlaylist(file.Name))
            {
                related.Add(file);
                continue;
            }

            var node = file;
            if (dir != null && file.Folder && DiscDirectory(Path.Combine(dir, file.Name), file.Name, probe))
                node = file with { Folder = false, Disc = true };
            var title = node.Folder || node.Disc ? node.Name : Path.GetFileNameWithoutExtension(node.Name);
            if (title.Length == 0) title = file.Name;
            visible.Add(new DisplayItem(node, title, related.Register(node, title)));
        }

        related.Match(ct);
        visible.Sort((l, r) => Compare(l.Node, r.Node));
        var result = new List<LibraryEntry>(visible.Count);
        foreach (var (file, title, extras) in visible)
        {
            ct.ThrowIfCancellationRequested();
            string key = file.Under(path);
            string? nfo = extras.Nfo;
            string? posterPath = extras.Poster?.Under(path);
            string? poster = file.Thumb ?? extras.Poster?.Thumb;
            if (dir != null)
            {
                if (extras.Poster != null) poster = Path.Combine(dir, extras.Poster.Name);
                if (probe && (file.Folder || file.Disc))
                {
                    string folder = Path.Combine(dir, file.Name);
                    if (poster == null && FindChild(folder, Covers) is { } image)
                    {
                        posterPath = LibraryPath.Join(key, image);
                        poster = Path.Combine(folder, image);
                    }
                    if (nfo == null && FindChild(folder, NfoFiles) is { } info)
                        nfo = LibraryPath.Join(key, info);
                }
            }
            else if (posterPath != null && source.Kind == SourceKind.WebDav && source.UserName == "")
                poster = WebDav.Resolve(source, posterPath).Address;

            result.Add(new LibraryEntry
            {
                Path = key,
                Name = file.Name,
                Title = title,
                IsFolder = file.Folder,
                IsImage = file.Image,
                IsVideo = !file.Folder && !file.Image && (file.Video || FileLibrary.IsVideoFile(file.Name)),
                IsDisc = file.Disc || (!file.Folder && Path.GetExtension(file.Name).Equals(".iso", StringComparison.OrdinalIgnoreCase)),
                IsPlaylist = !file.Folder && FileLibrary.IsPlaylist(file.Name),
                Size = file.Size,
                Modified = file.Modified,
                Poster = poster,
                PosterPath = posterPath,
                Nfo = nfo,
                Subtitles = extras.Subtitles ?? (IReadOnlyList<string>)[]
            });
        }
        return result;
    }

    private readonly record struct DisplayItem(FileNode Node, string Title, Attachments Extras);

    private static int Compare(FileNode left, FileNode right)
    {
        if (left.Folder != right.Folder) return left.Folder ? -1 : 1;
        if (left.Image != right.Image) return left.Image ? 1 : -1;
        int comparison = SortByName.Compare(left.Name, right.Name,
            CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);
        return comparison != 0 ? comparison : string.CompareOrdinal(left.Name, right.Name);
    }
}
