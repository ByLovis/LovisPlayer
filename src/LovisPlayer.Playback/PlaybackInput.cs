namespace LovisPlayer.Playback;

/// <summary>Only construct optical-device protocols from a local or Windows share path.</summary>
internal sealed record PlaybackInput(string Path, string? Alternate = null, bool IsDisc = false)
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    public static PlaybackInput Resolve(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.AsSpan().IndexOfAny('\0', '\r', '\n') >= 0)
            throw new MpvException(-4, "请提供有效的媒体路径。");

        if (path.Contains("://", StringComparison.Ordinal) && Uri.TryCreate(path, UriKind.Absolute, out var remote))
        {
            if (!remote.IsFile)
            {
                if (remote.Scheme is not ("http" or "https" or "ftp" or "ftps" or "sftp" or "rtmp" or "rtmps" or
                    "rtsp" or "rtsps" or "rtp" or "udp" or "srt" or "mms" or "mmsh" or "mmst"))
                    throw new MpvException(-4, "不支持此网络协议。");
                if (remote.AbsolutePath.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
                    throw new MpvException(-18, "光盘镜像需要随机读取。请先下载 ISO，或通过 Windows 共享目录打开。");
                return new(path);
            }
            path = remote.LocalPath;
        }
        return FileOrDisc(System.IO.Path.GetFullPath(path));
    }

    private static PlaybackInput FileOrDisc(string file)
    {
        file = System.IO.Path.TrimEndingDirectorySeparator(file);
        var name = System.IO.Path.GetFileName(file);
        if (name.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
        {
            if (!File.Exists(file)) throw new MpvException(-13, "找不到光盘镜像，请检查路径或访问权限。");
            return new("bd://longest/" + file, "dvd:///" + file, true);
        }

        var parent = System.IO.Path.GetDirectoryName(file);
        if (Names.Equals(name, "index.bdmv") || Names.Equals(name, "MovieObject.bdmv") ||
            Names.Equals(name, "VIDEO_TS.IFO"))
            file = parent ?? file;

        if (name.EndsWith(".mpls", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(System.IO.Path.GetFileNameWithoutExtension(name), out int list) && list is >= 0 and <= 99999 &&
            Names.Equals(System.IO.Path.GetFileName(parent), "PLAYLIST") &&
            System.IO.Path.GetDirectoryName(parent) is string bdmv &&
            Names.Equals(System.IO.Path.GetFileName(bdmv), "BDMV") &&
            System.IO.Path.GetDirectoryName(bdmv) is string root)
            return new($"bd://mpls/{list}/{root}", IsDisc: true);

        name = System.IO.Path.GetFileName(file);
        if (Names.Equals(name, "BDMV") && System.IO.Path.GetDirectoryName(file) is string bdRoot)
            return new("bd://longest/" + bdRoot, IsDisc: true);
        if (Names.Equals(name, "VIDEO_TS") && System.IO.Path.GetDirectoryName(file) is string dvdRoot)
            return new("dvd:///" + dvdRoot, IsDisc: true);

        if (!Directory.Exists(file)) return new(file);
        if (Directory.Exists(System.IO.Path.Combine(file, "BDMV")))
            return new("bd://longest/" + file, IsDisc: true);
        if (Directory.Exists(System.IO.Path.Combine(file, "VIDEO_TS")))
            return new("dvd:///" + file, IsDisc: true);
        if (File.Exists(System.IO.Path.Combine(file, "VIDEO_TS.IFO")))
            return new("dvd:///" + file, IsDisc: true);
        throw new MpvException(-17, "目录中没有 BDMV 或 VIDEO_TS 光盘结构。");
    }
}
