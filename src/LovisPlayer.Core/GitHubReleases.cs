using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LovisPlayer.Core;

public enum ReleaseStatus { Current, Available, NotPublished, RateLimited, Unavailable, Invalid }
public sealed record ReleaseCheck(ReleaseStatus Status, Version? Latest = null, UpdatePackage? Package = null);

public static class GitHubReleases
{
    public const string ProjectPage = "https://github.com/ByLovis/LovisPlayer";
    public const string ReleasePage = ProjectPage + "/releases/latest";
    private const string Endpoint = "https://api.github.com/repos/ByLovis/LovisPlayer/releases/latest";
    private const int MaxBytes = 512 * 1024;

    public static bool IsLocalBuild { get; } =
#if LOVIS_LOCAL
        true;
#else
        false;
#endif

    // A local preview should still offer the matching public build once it ships.
    public static bool IsUpgrade(Version latest, Version installed) =>
        latest > installed || IsLocalBuild && latest == installed && installed.ToString() == Endpoints.ClientVersion;

    private sealed record Release(
        [property: JsonPropertyName("tag_name")] string? Tag,
        [property: JsonPropertyName("draft")] bool? Draft,
        [property: JsonPropertyName("prerelease")] bool? Prerelease,
        [property: JsonPropertyName("assets")] ReleaseAsset?[]? Assets);

    public static async Task<ReleaseCheck> CheckAsync(HttpClient http, Version current, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var installed = new Version(current.Major, current.Minor, Math.Max(current.Build, 0));
        using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint);
        request.Headers.UserAgent.ParseAdd($"LovisPlayer/{installed}");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2026-03-10");

        // ResponseHeadersRead leaves the body outside HttpClient's timeout.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(http.Timeout);
        var token = deadline.Token;
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) return new(ReleaseStatus.NotPublished);
            if (response.StatusCode == HttpStatusCode.TooManyRequests ||
                response.StatusCode == HttpStatusCode.Forbidden && (response.Headers.RetryAfter != null ||
                    response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.Contains("0")))
                return new(ReleaseStatus.RateLimited);
            if (response.StatusCode != HttpStatusCode.OK) return new(ReleaseStatus.Unavailable);

            await response.Content.LoadIntoBufferAsync(MaxBytes, token).ConfigureAwait(false);
            using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var release = await JsonSerializer.DeserializeAsync<Release>(body, cancellationToken: token).ConfigureAwait(false);
            if (release is not { Draft: false, Prerelease: false, Tag: { } tag }) return new(ReleaseStatus.Invalid);
            if (tag.StartsWith('v')) tag = tag[1..];
            if (!Version.TryParse(tag, out var latest) || latest.Build < 0 || latest.Revision >= 0 || latest.ToString() != tag)
                return new(ReleaseStatus.Invalid);
            if (!IsUpgrade(latest, installed)) return new(ReleaseStatus.Current, latest);
            return new(ReleaseStatus.Available, latest, UpdatePackage.FromRelease(latest, release.Tag, release.Assets));
        }
        catch (JsonException) { return new(ReleaseStatus.Invalid); }
        catch (HttpRequestException e) when (e.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            return new(ReleaseStatus.Invalid);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            return new(ReleaseStatus.Unavailable);
        }
    }
}
