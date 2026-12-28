using System.Security.Cryptography;
using System.Text.Json;
using LovisPlayer.Playback;

namespace LovisPlayer.Desktop.Services;

/// <summary>Opt-in, per-Windows-user cache. A missing window and a verified silent window are distinct.</summary>
internal sealed class CaptionCache
{
    public const int WindowSeconds = 12;
    private const int MaxBytes = 8192;
    private const int FilesPerPrefix = 32;
    private static readonly Lock Writes = new();
    private readonly string _directory;
    private readonly byte[] _identity;

    private CaptionCache(string root, byte[] identity)
    {
        _directory = Path.Combine(root, "speech-cache");
        _identity = identity;
    }

    public static Task<CaptionCache?> CreateAsync(string root, MediaSession session, PlaybackTrack audio,
        CaptionModel model, string language, CancellationToken ct, int? edition = null) => Task.Run<CaptionCache?>(() =>
    {
        if (audio.External || audio.Type != "audio") return null;
        try
        {
            // Do not key a track by a signed URL, a relay port or a session-specific transcode.
            object media;
            var source = session.Item.Source;
            if (session.Ticket is { Transcoding: false, Source: { Size: > 0 } version } ticket &&
                source is { Kind: SourceKind.Emby } && !string.IsNullOrWhiteSpace(source.UserId) &&
                !string.IsNullOrWhiteSpace(source.Key) && !string.IsNullOrWhiteSpace(ticket.ItemId) &&
                !string.IsNullOrWhiteSpace(version.Id) && audio.FfmpegIndex >= 0)
            {
                media = new
                {
                    source.Key,
                    source.ServerId,
                    source.UserId,
                    ticket.ItemId,
                    version.Id,
                    version.Size,
                    Duration = version.RunTimeTicks ?? session.Media?.RunTimeTicks
                };
            }
            else if (!session.IsRemote && session.Ticket == null && Path.IsPathFullyQualified(session.Address) &&
                FileLibrary.IsMedia(session.Address) &&
                Path.GetExtension(session.Address).ToLowerInvariant() is not (".iso" or ".m3u8" or ".mpd" or ".strm"))
            {
                var file = new FileInfo(session.Address);
                if (!file.Exists || file.Length == 0) return null;
                media = new { Key = source?.Key, file.FullName, file.Length, Modified = file.LastWriteTimeUtc.Ticks };
            }
            else return null;

            // Preserve existing single-timeline keys. Distinguish explicit
            // edition zero from an unqualified track, including translations.
            if (edition is int selected) media = new { Source = media, Edition = selected };
            return new CaptionCache(root, SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                Schema = 1,
                WindowSeconds,
                media,
                audio.Id,
                audio.FfmpegIndex,
                audio.Codec,
                Model = model.Sha256,
                language
            })));
        }
        catch (Exception e) when (Unavailable(e)) { return null; }
    }, ct);

    // Keep translations within the same opt-in quota, tied to both the original
    // media/track and the engine, target and exact transcribed segment.
    internal CaptionCache ForTranslation(byte[] identity) =>
        new(Path.GetDirectoryName(_directory)!, SHA256.HashData([.. _identity, .. identity]));

    private byte[] Key(int window)
    {
        byte[] bytes = [.. _identity, .. BitConverter.GetBytes(window)];
        return SHA256.HashData(bytes);
    }
    private string PathFor(byte[] key) => Path.Combine(_directory, Convert.ToHexStringLower(key) + ".bin");

    public Task<SpeechLine[]?> ReadAsync(int window, CancellationToken ct) => Task.Run<SpeechLine[]?>(() =>
    {
        try
        {
            byte[] key = Key(window);
            using var file = new FileStream(PathFor(key), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is <= 0 or > MaxBytes) return null;
            byte[] bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            byte[] clear = ProtectedData.Unprotect(bytes, key, DataProtectionScope.CurrentUser);
            try
            {
                ct.ThrowIfCancellationRequested();
                var lines = JsonSerializer.Deserialize<SpeechLine[]>(clear);
                return lines != null && Valid(window, lines) ? lines : null;
            }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
        catch (Exception e) when (Unavailable(e)) { return null; }
    }, ct);

    public Task WriteAsync(int window, SpeechLine[] lines, CancellationToken ct) => Task.Run(() =>
    {
        if (!Valid(window, lines)) return;
        try
        {
            byte[] key = Key(window);
            byte[] clear = JsonSerializer.SerializeToUtf8Bytes(lines);
            byte[] bytes;
            try { bytes = ProtectedData.Protect(clear, key, DataProtectionScope.CurrentUser); }
            finally { CryptographicOperations.ZeroMemory(clear); }
            if (bytes.Length > MaxBytes) return;
            lock (Writes)
            {
                ct.ThrowIfCancellationRequested();
                var folder = Directory.CreateDirectory(_directory);
                if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
                string path = PathFor(key);
                string temp = path + "." + Guid.NewGuid().ToString("N") + ".part";
                var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                try
                {
                    using (stream) stream.Write(bytes);
                    ct.ThrowIfCancellationRequested();
                    File.Move(temp, path, overwrite: true);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }

                // 256 hash prefixes × 32 entries × 8 KiB = 64 MiB. Only inspect this prefix.
                string prefix = Path.GetFileName(path)[..2];
                foreach (var old in folder.EnumerateFiles(prefix + "*.bin")
                    .Where(f => f.Name.Length == 68 && f.Name[..64].All(char.IsAsciiHexDigit))
                    .OrderByDescending(f => f.LastWriteTimeUtc).Skip(FilesPerPrefix))
                    old.Delete();
            }
        }
        catch (Exception e) when (Unavailable(e)) { }
    }, ct);

    private static bool Valid(int window, SpeechLine[] lines)
    {
        double start = (double)window * WindowSeconds;
        return window >= 0 && lines.Length <= 256 && lines.All(line =>
            line != null && line.Start >= start && line.End > line.Start && line.End <= start + WindowSeconds &&
            !string.IsNullOrWhiteSpace(line.Text) && line.Text.Length <= 4096);
    }

    private static bool Unavailable(Exception e) =>
        e is IOException or UnauthorizedAccessException or CryptographicException or JsonException or ArgumentException;
}
