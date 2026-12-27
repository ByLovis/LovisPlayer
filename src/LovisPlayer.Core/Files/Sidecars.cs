namespace LovisPlayer.Core;

internal sealed class Attachments
{
    public List<string>? Subtitles { get; private set; }
    public FileNode? Poster { get; private set; }
    public string? Nfo { get; set; }
    private int _posterRank = int.MaxValue;

    public void AddSubtitle(string path) => (Subtitles ??= []).Add(path);

    public void Cover(FileNode file, int rank)
    {
        if (rank >= _posterRank) return;
        _posterRank = rank;
        Poster = file;
    }
}

/// <summary>Index titles once. Match every sidecar to the longest relevant stem, without trying all name/extension pairs.</summary>
internal sealed class Sidecars(string parent)
{
    private readonly Dictionary<string, Attachments> _titles = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FileNode> _files = [];
    private readonly HashSet<string> _indexes = new(StringComparer.OrdinalIgnoreCase);
    private int _mediaCount;
    private Attachments? _single;

    public Attachments Register(FileNode file, string title)
    {
        if (!_titles.TryGetValue(title, out var group))
            _titles[title] = group = new Attachments();
        if (!file.Folder)
        {
            _titles[file.Name] = group;
            _single = ++_mediaCount == 1 ? group : null;
        }
        return group;
    }

    public void Add(FileNode file)
    {
        string ext = Path.GetExtension(file.Name).ToLowerInvariant();
        if (ext == ".idx") _indexes.Add(Path.GetFileNameWithoutExtension(file.Name));
        if (ext is ".jpg" or ".jpeg" or ".png" or ".bmp" or ".webp" or ".nfo" ||
            FileLibrary.IsSubtitle(file.Name)) _files.Add(file);
    }

    public void Match(CancellationToken ct)
    {
        foreach (var file in _files)
        {
            ct.ThrowIfCancellationRequested();
            string stem = Path.GetFileNameWithoutExtension(file.Name);
            string ext = Path.GetExtension(file.Name).ToLowerInvariant();
            switch (ext)
            {
                case ".jpg" or ".jpeg" or ".png" or ".bmp" or ".webp":
                    Cover(file, stem, ext);
                    break;
                case ".nfo":
                    if (_titles.TryGetValue(stem, out var item)) item.Nfo = LibraryPath.Join(parent, file.Name);
                    else if (_single != null && stem.Equals("movie", StringComparison.OrdinalIgnoreCase))
                        _single.Nfo ??= LibraryPath.Join(parent, file.Name);
                    break;
                default:
                    // A VobSub index loads its paired bitmap file. Do not add the bitmap a second time.
                    if (ext != ".sub" || !_indexes.Contains(stem)) Subtitle(file, stem);
                    break;
            }
        }
        foreach (var attachment in _titles.Values)
            if (attachment.Subtitles is { Count: > 1 } subtitles) subtitles.Sort(StringComparer.OrdinalIgnoreCase);
    }

    private void Cover(FileNode file, string stem, string ext)
    {
        int format = ext switch { ".jpg" => 0, ".png" => 1, ".jpeg" => 2, ".webp" => 3, _ => 4 };
        if (_titles.TryGetValue(stem, out var item)) item.Cover(file, 10 + format);
        if (stem.EndsWith("-poster", StringComparison.OrdinalIgnoreCase) ||
            stem.EndsWith(".poster", StringComparison.OrdinalIgnoreCase))
            _titles.GetValueOrDefault(stem[..^7])?.Cover(file, format);
        if (stem.EndsWith("-thumb", StringComparison.OrdinalIgnoreCase) ||
            stem.EndsWith(".thumb", StringComparison.OrdinalIgnoreCase))
            _titles.GetValueOrDefault(stem[..^6])?.Cover(file, 20 + format);
        if (_single != null && stem.ToLowerInvariant() is "poster" or "folder" or "cover")
            _single.Cover(file, 30 + format);
    }

    private void Subtitle(FileNode file, string stem)
    {
        // E01.zh-Hans.ass belongs to E01, never E010.
        for (int i = 0; i < 10; i++)
        {
            if (_titles.TryGetValue(stem, out var item))
            {
                item.AddSubtitle(LibraryPath.Join(parent, file.Name));
                return;
            }
            int cut = stem.AsSpan().LastIndexOfAny(".-_ [(");
            if (cut <= 0) break;
            stem = stem[..cut];
        }
    }
}
