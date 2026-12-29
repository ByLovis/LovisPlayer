using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace LovisPlayer.Core;

internal sealed record ReleaseAsset(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("state")] string? State,
    [property: JsonPropertyName("browser_download_url")] string? Url,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("digest")] string? Digest);

/// <summary>A single stable release, pinned to the expected installer and its checksums.</summary>
public sealed class UpdatePackage
{
    private sealed record Asset(string Name, Uri Url, long Size, string Hash);
    private readonly Asset _setup, _manifest;
    public Version Version { get; }
    public long Size => _setup.Size;

    private UpdatePackage(Version version, Asset setup, Asset manifest) =>
        (Version, _setup, _manifest) = (version, setup, manifest);

    internal static UpdatePackage? FromRelease(Version version, string tag, ReleaseAsset?[]? assets)
    {
        if (assets == null || tag != $"v{version}") return null;
        var setup = Find($"LovisPlayer-{version}-Setup-x64.exe", 512 * 1024 * 1024);
        var sums = Find("SHA256SUMS.txt", 64 * 1024);
        return setup != null && sums != null ? new(version, setup, sums) : null;

        Asset? Find(string name, int max)
        {
            var matches = assets.Where(x => string.Equals(x?.Name, name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            var url = $"{GitHubReleases.ProjectPage}/releases/download/{tag}/{name}";
            if (matches.Length != 1 || matches[0] is not { State: "uploaded", Digest: { Length: 71 } digest } a ||
                a.Name != name || a.Url != url || a.Size <= 0 || a.Size > max ||
                !digest.StartsWith("sha256:", StringComparison.Ordinal) || !digest[7..].All(char.IsAsciiHexDigit)) return null;
            return new(name, new Uri(url), a.Size, digest[7..]);
        }
    }

    public async Task<string> DownloadAsync(HttpClient http, string directory, IProgress<int> progress, CancellationToken ct)
    {
        using var manifest = new MemoryStream();
        await CopyAsync(http, _manifest, manifest, null, ct).ConfigureAwait(false);
        var entries = Encoding.UTF8.GetString(manifest.ToArray()).Split('\n')
            .Select(line => line.TrimEnd('\r')).Where(line => !line.StartsWith('#') &&
                line.EndsWith(_setup.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (entries.Length != 1 || !entries[0].Equals($"{_setup.Hash}  {_setup.Name}", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();

        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"{Guid.NewGuid():N}-{_setup.Name}");
        string part = path + ".part";
        try
        {
            await using (var file = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                await CopyAsync(http, _setup, file, progress, ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            // Keep Windows' Internet-zone checks when ShellExecute opens the installer.
            if (OperatingSystem.IsWindows())
                File.WriteAllText(part + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", Encoding.ASCII);
            File.Move(part, path);
            return path;
        }
        finally
        {
            try { File.Delete(part); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    // Revalidate the on-disk bytes after user confirmation. Keep the read lease
    // through ShellExecute so a pending installer cannot change between the two.
    public async Task<FileStream> OpenVerifiedAsync(string path, CancellationToken ct)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            if (file.Length != Size) throw new InvalidDataException();
            CheckHash(_setup, await SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private static void CheckHash(Asset asset, byte[] hash)
    {
        if (!asset.Hash.Equals(Convert.ToHexString(hash), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
    }

    private static async Task CopyAsync(HttpClient http, Asset asset, Stream output, IProgress<int>? progress, CancellationToken ct)
    {
        using var response = await OpenAssetAsync(http, asset.Url, ct).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength is long size && size != asset.Size)
            throw new InvalidDataException();

        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(TimeSpan.FromSeconds(30));
        await using var input = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] block = new byte[65536];
        long total = 0;
        int last = 0;
        while (true)
        {
            int read = await input.ReadAsync(block, idle.Token).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > asset.Size) throw new InvalidDataException();
            digest.AppendData(block, 0, read);
            await output.WriteAsync(block.AsMemory(0, read), idle.Token).ConfigureAwait(false);
            idle.CancelAfter(TimeSpan.FromSeconds(30));
            int percent = (int)(total * 100 / asset.Size);
            if (percent > last) progress?.Report(last = percent);
        }
        if (total != asset.Size) throw new InvalidDataException();
        CheckHash(asset, digest.GetHashAndReset());
    }

    // UpdatesHttp has no credentials, cookies or automatic redirects.
    private static async Task<HttpResponseMessage> OpenAssetAsync(HttpClient http, Uri url, CancellationToken ct)
    {
        for (int hop = 0; hop < 4; hop++)
        {
            var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK) return response;
            using (response)
            {
                if (response.StatusCode is not (HttpStatusCode.Redirect or HttpStatusCode.MovedPermanently or
                    HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
                    throw new HttpRequestException("Release asset unavailable.", null, response.StatusCode);
                if (response.Headers.Location is not { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true,
                    UserInfo: "", IdnHost: "release-assets.githubusercontent.com" or "objects.githubusercontent.com" } next)
                    throw new InvalidDataException();
                url = next;
            }
        }
        throw new InvalidDataException();
    }
}
