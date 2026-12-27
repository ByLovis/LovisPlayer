namespace LovisPlayer.Core;

internal static class LibraryPath
{
    public static string Normalize(string path)
    {
        if (path.StartsWith("//", StringComparison.Ordinal) || path.Contains('\\') ||
            path.Contains("://", StringComparison.Ordinal))
            throw new InvalidDataException("目录路径无效。");
        path = path.Trim('/');
        if (path.Length == 0) return "/";
        if (path.Split('/').Any(p => !ValidName(p))) throw new InvalidDataException("目录路径包含非法片段。");
        return "/" + path;
    }

    public static bool ValidName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name is not ("." or "..") &&
        !name.AsSpan().ContainsAny('/', '\\') && !name.Any(char.IsControl);

    public static string Join(string path, string name) => path == "/" ? "/" + name : path + "/" + name;

    public static string WithRoot(LibrarySource source, string path)
    {
        string root = Normalize(source.Root);
        return root == "/" ? path : path == "/" ? root : root + path;
    }

    // Encode exactly one name at a time so #, ?, + and literal percent sequences remain file names.
    public static string Encode(string path)
    {
        if (path == "/") return "";
        return string.Join('/', path.Trim('/').Split('/').Select(Endpoints.Escape));
    }

    public static string Local(LibrarySource source, string path)
    {
        string root = LocalRoot(source.Address);
        if (path == "/") return root;
        string[] parts = path.Trim('/').Split('/');
        foreach (string part in parts) CheckLocalName(part);
        string result = root;
        foreach (string name in parts)
        {
            result = Path.Combine(result, name);
            // Do not follow descendant symlinks or junctions to arbitrary files or UNC shares.
            // Cloud Files placeholders also carry ReparsePoint and must remain playable.
            var info = new FileInfo(result);
            if (info.Attributes == (FileAttributes)(-1)) throw new FileNotFoundException("文件或目录已被移除。");
            if (IsLink(info)) throw new InvalidDataException("请直接添加链接指向的目录。");
        }
        return result;
    }

    private static void CheckLocalName(string name)
    {
        if (!ValidName(name) || name.EndsWith('.') || name.EndsWith(' ') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("文件名无效。");
        // Windows interprets reserved names even with an extension, e.g. NUL.mp4.
        int dot = name.IndexOf('.');
        string stem = (dot < 0 ? name : name[..dot]).TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && stem[..3] is "COM" or "LPT" && "123456789¹²³".Contains(stem[3])))
            throw new InvalidDataException("文件名为 Windows 设备保留名称。");
    }

    public static bool IsLink(FileSystemInfo info)
    {
        var attrs = info.Attributes;
        return attrs != (FileAttributes)(-1) && attrs.HasFlag(FileAttributes.ReparsePoint)
            && info.LinkTarget != null;
    }

    public static string LocalRoot(string address)
    {
        if (!Path.IsPathFullyQualified(address) || address.StartsWith(@"\\?\", StringComparison.Ordinal)
            || address.StartsWith(@"\\.\", StringComparison.Ordinal) || address.Contains("://", StringComparison.Ordinal))
            throw new ArgumentException("请选择完整本地路径或 Windows 共享路径。");
        var root = Path.GetFullPath(address);
        if (root.StartsWith(@"\\", StringComparison.Ordinal) &&
            (root.StartsWith(@"\\?\", StringComparison.Ordinal) || root.StartsWith(@"\\.\", StringComparison.Ordinal)
            || root.TrimStart('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries).Length < 2))
            throw new ArgumentException(@"共享路径格式应为 \\服务器\共享名。");
        foreach (string part in root[Path.GetPathRoot(root)!.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
            CheckLocalName(part);
        return root;
    }

    public static Uri WebRoot(LibrarySource source)
    {
        if (source.Address.AsSpan().ContainsAny('?', '#'))
            throw new ArgumentException("服务器地址应为完整目录，文件名中的 ? 和 # 请进行 URL 编码。");
        return Endpoints.Normalize(source.Address);
    }

    public static bool TryWeb(Uri root, string? link, out Uri uri)
    {
        if (!string.IsNullOrWhiteSpace(link) && !link.Contains('\\') && !link.Any(char.IsControl)
            && Uri.TryCreate(root, link, out var candidate) && Endpoints.IsWeb(candidate)
            && candidate.UserInfo == "")
        {
            uri = candidate;
            return true;
        }
        uri = null!;
        return false;
    }
}
