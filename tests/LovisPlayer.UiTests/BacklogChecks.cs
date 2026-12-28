using System.Net.Http;
using LovisPlayer.Core;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

internal static partial class Program
{
    // Intentionally leave readers idle while the real relay delivers one
    // continuous range. No fixture data, second fetch or artificial server.
    private static async Task CheckBacklogAsync(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new TestFailure("An authorized HTTPS video is required.");
        var root = Directory.CreateTempSubdirectory("LovisPlayer-backlog-");
        try
        {
            const int mib = 1024 * 1024, total = 64 * mib, size = 65536;
            using var app = new PlayerServices(root.FullName);
            app.Settings.Player.BufferMb = 48;
            app.Settings.Player.DiskCache = false;
            app.Settings.KeepHistory = app.Settings.ReportProgress = false;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            await using var session = new MediaSession(app, new PlayItem("Remote buffer", url) { IsTest = true });
            await session.PrepareAsync(deadline.Token);
            var raw = session.Buffer ?? throw new TestFailure("Missing shared buffer.");
            raw.TrackExtraction(0, 0, 0);
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            using var request = new HttpRequestMessage(HttpMethod.Get, session.Address);
            request.Headers.Range = new(0, total - 1);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            var block = new byte[size];
            byte[]? original = null;
            const int offset = 4 * mib;
            for (int at = 0; at < total; at += size)
            {
                await stream.ReadExactlyAsync(block, deadline.Token);
                if (at == offset) original = [.. block];
            }
            while (raw.SpilledBytes < mib || !raw.Contains(total - 1)) await Task.Delay(25, deadline.Token);
            if (original == null || raw.Copy(offset, block) != size || !block.AsSpan().SequenceEqual(original) ||
                raw.Contains(total) || raw.Copy(total, block) != 0 || raw.StoredBytes > 64L * mib)
                throw new TestFailure("Evicted page or sparse coverage changed.");
            Console.WriteLine($"  Relay {total / mib} MiB, raw {raw.StoredBytes / (double)mib:F2} MiB, overflow {raw.SpilledBytes / (double)mib:F2} MiB.");
            raw.TrackExtraction(0, 1, 0);
            raw.TrackExtraction(0, 20, 20);
            while (raw.Contains(offset)) await Task.Delay(25, deadline.Token);
            await session.DisposeAsync();
            if (raw.Length != 0 || raw.StoredBytes != 0 || raw.Contains(total - 1))
                throw new TestFailure("Session did not release track storage.");
            Console.WriteLine("PASS  Real relay eviction, byte-for-byte recovery, missing range, retirement and cleanup.");
        }
        finally { root.Delete(recursive: true); }
    }
}
