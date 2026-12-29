using System.Net;
using LovisPlayer.Core;

namespace LovisPlayer.Tests;

internal static class GitHubReleaseTests
{
    private sealed class Handler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Get ||
                request.RequestUri?.AbsoluteUri != "https://api.github.com/repos/ByLovis/LovisPlayer/releases/latest" ||
                request.Headers.UserAgent.ToString() != "LovisPlayer/0.5.7" ||
                request.Headers.Accept.ToString() != "application/vnd.github+json" ||
                request.Headers.GetValues("X-GitHub-Api-Version").Single() != "2026-03-10" ||
                request.Headers.Authorization != null || request.Headers.Contains("Cookie"))
                throw new InvalidOperationException("Unexpected GitHub release request.");
            return Task.FromResult(respond());
        }
    }

    public static async Task RunAsync()
    {
        static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
        static string Stable(string tag) => $$"""{"tag_name":"{{tag}}","draft":false,"prerelease":false}""";
        static async Task Expect(Func<HttpResponseMessage> respond, ReleaseStatus status, Version? latest = null)
        {
            using var http = new HttpClient(new Handler(respond));
            var result = await GitHubReleases.CheckAsync(http, new(0, 5, 7, 0), CancellationToken.None);
            if (result != new ReleaseCheck(status, latest))
                throw new InvalidOperationException($"Expected GitHub release {status} {latest}, got {result}.");
        }

        await Expect(() => Json(Stable("v0.5.10")), ReleaseStatus.Available, new(0, 5, 10));
        await Expect(() => Json(Stable("0.5.7")), ReleaseStatus.Current, new(0, 5, 7));
        await Expect(() => Json(Stable("v0.4.99")), ReleaseStatus.Current, new(0, 4, 99));
        var running = Version.Parse(Endpoints.ClientVersion);
        if (GitHubReleases.IsUpgrade(running, running) != GitHubReleases.IsLocalBuild)
            throw new InvalidOperationException("Only a local preview should offer the matching stable build.");
        foreach (string invalid in new[] {
            "{", "{}", """{"tag_name":7}""", Stable("v1.2"), Stable("v2.0.0-rc1"), Stable("1.2.3.4"),
            """{"tag_name":"v1.0.0"}""", """{"tag_name":"v1.0.0","draft":false}""",
            """{"tag_name":"v1.0.0","draft":true,"prerelease":false}""",
            """{"tag_name":"v1.0.0","draft":false,"prerelease":true}"""
        })
            await Expect(() => Json(invalid), ReleaseStatus.Invalid);

        await Expect(() => new(HttpStatusCode.NotFound), ReleaseStatus.NotPublished);
        await Expect(() => new(HttpStatusCode.TooManyRequests), ReleaseStatus.RateLimited);
        await Expect(() => new(HttpStatusCode.Forbidden) { Headers = { { "X-RateLimit-Remaining", "0" } } }, ReleaseStatus.RateLimited);
        await Expect(() => new(HttpStatusCode.Forbidden), ReleaseStatus.Unavailable);
        await Expect(() => new(HttpStatusCode.Redirect), ReleaseStatus.Unavailable);
        await Expect(() => throw new HttpRequestException(), ReleaseStatus.Unavailable);
        await Expect(() => throw new TaskCanceledException(), ReleaseStatus.Unavailable);

        // The document is valid, so only the byte limit should reject a chunked response.
        await Expect(() =>
        {
            var response = Json(Stable("v2.0.0") + new string(' ', 512 * 1024));
            response.Content.Headers.ContentLength = null;
            return response;
        }, ReleaseStatus.Invalid);

        using var cancel = new CancellationTokenSource();
        using var client = new HttpClient(new Handler(() =>
        {
            cancel.Cancel();
            throw new TaskCanceledException();
        }));
        try { await GitHubReleases.CheckAsync(client, new(0, 5, 7), cancel.Token); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return; }
        throw new InvalidOperationException("The release check ignored caller cancellation.");
    }
}
