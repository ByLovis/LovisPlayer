using System.Security.Cryptography;
using System.Text.Json;
using LovisPlayer.Playback;

namespace LovisPlayer.Desktop.Services;

internal sealed record TranslatedSubtitles(SubtitleCue[] Source, string[] Translations);

/// <summary>Persistent per-episode results. Model, API endpoint and credentials are intentionally absent from the key.</summary>
internal sealed class SubtitleCache(string directory)
{
    public static Task<byte[]> KeyAsync(MediaSession session, PlaybackTrack track, int? edition, string target,
        SubtitleCue[]? external, CancellationToken ct)
    {
        string item = session.Item.Key;
        var source = session.Ticket?.Source;
        int? stream = session.SubtitleIndex(track);
        string? file = !track.External && source == null && Path.IsPathFullyQualified(session.Address) ? session.Address : null;
        return Task.Run(() =>
        {
            // External text is already decoded. Fingerprint it instead of the relay's per-session URL or mpv ID.
            var info = file == null ? null : new FileInfo(file);
            return SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                item,
                edition,
                version = source?.Id,
                size = source?.Size ?? info?.Length,
                modified = info?.LastWriteTimeUtc.Ticks,
                track.External,
                track.Codec,
                stream = stream ?? (track.External ? (int?)null : track.Id),
                target = target.Trim().ToLowerInvariant(),
                external
            }));
        }, ct);
    }

    private string FileName(byte[] key) => Path.Combine(directory, Convert.ToHexStringLower(key) + ".bin");

    // Do not share vocabulary between libraries, series, target languages or model providers.
    public static byte[]? GlossaryKey(PlayItem item, SubtitleTranslationOptions options, string target)
    {
        if (!options.IncludeContext || item.Source is not { Kind: SourceKind.Emby } server ||
            item.Media?.SeriesId is not { Length: > 0 } series) return null;
        return SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            server.Key,
            series,
            target = target.Trim().ToLowerInvariant(),
            endpoint = options.ChatEndpoint().AbsoluteUri
        }));
    }

    private T? Read<T>(byte[] key)
    {
        byte[] protectedBytes = File.ReadAllBytes(FileName(key));
        byte[] bytes = ProtectedData.Unprotect(protectedBytes, key, DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<T>(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    // Vocabulary is optional. A missing or damaged glossary should not invalidate a complete translation.
    public Task<Dictionary<string, string>?> ReadGlossaryAsync(byte[] key, CancellationToken ct) => Task.Run(() =>
    {
        try { return Read<Dictionary<string, string>>(key); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        { return null; }
    }, ct);

    public async Task WriteGlossaryAsync(byte[] key, IReadOnlyDictionary<string, string> terms, CancellationToken ct)
    {
        try { await WriteProtectedAsync(key, terms, ct); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException) { }
    }

    public Task<TranslatedSubtitles?> ReadAsync(byte[] key, CancellationToken ct) => Task.Run(() =>
    {
        try
        {
            var result = Read<TranslatedSubtitles>(key);
            if (result is not { Source: not null, Translations: not null } ||
                result.Source.Length != result.Translations.Length || result.Translations.Any(string.IsNullOrWhiteSpace))
                throw new JsonException();
            SubtitleCue.Validate(result.Source);
            return result;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (Exception e) when (e is JsonException or CryptographicException or InvalidDataException)
        {
            throw new InvalidDataException("本地译文损坏，请手动刷新翻译。");
        }
    }, ct);

    public Task WriteAsync(byte[] key, TranslatedSubtitles result, CancellationToken ct) =>
        WriteProtectedAsync(key, result, ct);

    private Task WriteProtectedAsync<T>(byte[] key, T result, CancellationToken ct) => Task.Run(() =>
    {
        Directory.CreateDirectory(directory);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(result);
        byte[] encrypted;
        try { encrypted = ProtectedData.Protect(bytes, key, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        string temp = Path.Combine(directory, Path.GetRandomFileName());
        var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (file)
            {
                file.Write(encrypted);
                file.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temp, FileName(key), overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }, ct);
}
