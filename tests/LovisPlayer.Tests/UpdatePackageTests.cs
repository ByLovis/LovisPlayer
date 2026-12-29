using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using LovisPlayer.Core;

namespace LovisPlayer.Tests;

internal static class UpdatePackageTests
{
    private const string Root = GitHubReleases.ProjectPage + "/releases/download/v9.8.7/";
    private const string Name = "LovisPlayer-9.8.7-Setup-x64.exe";
    private const string Cdn = "https://release-assets.githubusercontent.com/example";
    private static readonly byte[] Bytes = [1, 2, 3, 4];
    private static string Digest(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
    private static object Asset(string name, byte[] data, string? url = null) => new
    {
        name, size = data.Length, state = "uploaded", browser_download_url = url ?? Root + name,
        digest = "sha256:" + Digest(data)
    };

    private enum Fault { None, WrongUrl, Duplicate, Redirect, Manifest, Tampered, Truncated }
    private sealed class Handler(Fault fault) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string expected = fault == Fault.Manifest ? new string('0', 64) : Digest(Bytes);
            byte[] sums = Encoding.ASCII.GetBytes($"{expected}  {Name}\n# notes\n");
            var setup = Asset(Name, Bytes, fault == Fault.WrongUrl ? "https://example.invalid/other" : null);
            var assets = new List<object> { setup, Asset("SHA256SUMS.txt", sums) };
            if (fault == Fault.Duplicate) assets.Add(setup);
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            switch (request.RequestUri?.AbsoluteUri)
            {
                case "https://api.github.com/repos/ByLovis/LovisPlayer/releases/latest":
                    response.Content = JsonContent.Create(new { tag_name = "v9.8.7", draft = false, prerelease = false, assets });
                    break;
                case Root + "SHA256SUMS.txt":
                    response.Content = new ByteArrayContent(sums);
                    break;
                case Root + Name when fault != Fault.Manifest:
                    response.StatusCode = HttpStatusCode.Redirect;
                    response.Headers.Location = new(fault == Fault.Redirect ? "https://example.invalid/update" : Cdn);
                    break;
                case Cdn:
                    response.Content = new ByteArrayContent(fault switch
                    {
                        Fault.Tampered => [1, 2, 3, 0],
                        Fault.Truncated => [1, 2],
                        _ => Bytes
                    });
                    break;
                default: throw new InvalidOperationException("Unexpected update request.");
            }
            return Task.FromResult(response);
        }
    }

    public static async Task RunAsync()
    {
        var directory = Directory.CreateTempSubdirectory("LovisPlayer-download-");
        try
        {
            foreach (var fault in Enum.GetValues<Fault>())
            {
                using var http = new HttpClient(new Handler(fault));
                var result = await GitHubReleases.CheckAsync(http, new Version(9, 8, 6), default);
                if (result.Status != ReleaseStatus.Available) throw new InvalidOperationException("Missing available version.");
                if (fault is Fault.WrongUrl or Fault.Duplicate)
                {
                    if (result.Package != null) throw new InvalidOperationException("Trusted an ambiguous or foreign installer.");
                    continue;
                }
                var package = result.Package ?? throw new InvalidOperationException("No package.");
                try
                {
                    string path = await package.DownloadAsync(http, directory.FullName, new Progress<int>(), default);
                    if (fault != Fault.None) throw new InvalidOperationException($"Accepted update with fault {fault}.");
                    using (await package.OpenVerifiedAsync(path, default)) { }
                    File.WriteAllBytes(path, [4, 3, 2, 1]);
                    try
                    {
                        using var changed = await package.OpenVerifiedAsync(path, default);
                        throw new InvalidOperationException("Accepted changed download after user confirmation.");
                    }
                    catch (InvalidDataException) { }
                    File.Delete(path);
                }
                catch (InvalidDataException) when (fault != Fault.None) { }
                if (directory.EnumerateFiles().Any()) throw new InvalidOperationException("Left partial update files.");
            }
        }
        finally { directory.Delete(recursive: true); }
        Console.WriteLine("PASS  Release origin, redirect, size, checksums, partial cleanup and pre-launch validation.");
    }

    // Explicit opt-in. Never execute downloaded binaries or change the installed app.
    public static async Task CheckLiveAsync()
    {
        var directory = Directory.CreateTempSubdirectory("LovisPlayer-download-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            using var http = Endpoints.Client(TimeSpan.FromSeconds(10));
            var result = await GitHubReleases.CheckAsync(http, new Version(0, 0, 0), timeout.Token);
            var package = result.Package ?? throw new InvalidOperationException($"Update not ready: {result.Status}.");
            string path = await package.DownloadAsync(http, directory.FullName, new Progress<int>(), timeout.Token);
            using var file = await package.OpenVerifiedAsync(path, timeout.Token);
            var info = FileVersionInfo.GetVersionInfo(path);
            if (info.FileVersion?.Trim() != $"{package.Version}.0" || info.ProductName?.Trim() != "LovisPlayer" ||
                info.CompanyName?.Trim() != "ByLovis") throw new InvalidDataException("Unexpected setup metadata.");
            Console.WriteLine($"PASS  GitHub v{package.Version} verified {file.Length} bytes, no launch.");
        }
        finally { directory.Delete(recursive: true); }
    }
}
