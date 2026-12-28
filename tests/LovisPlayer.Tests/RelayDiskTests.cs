using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using LovisPlayer.Core;

namespace LovisPlayer.Tests;

public static partial class RelayTests
{
    private static async Task DiskSeekAsync(HttpClient viewer)
    {
        const int mib = 1024 * 1024;
        const int seek = 32 * mib + 173;
        var data = new byte[64 * mib + 317];
        new Random(4901).NextBytes(data);
        var requests = new ConcurrentQueue<long>();
        using var upstream = new HttpClient(new Handler((request, _) =>
        {
            var range = request.Headers.Range!.Ranges.Single();
            int first = (int)range.From!.Value, last = (int)(range.To ?? data.Length - 1);
            requests.Enqueue(first);
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(data, first, last - first + 1)
            };
            response.Headers.ETag = new EntityTagHeaderValue("\"movie\"");
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(first, last, data.Length);
            return Task.FromResult(response);
        }));
        await using var relay = new MediaRelay(upstream);
        var bytes = new PlaybackBytes(12, 8, preferDisk: true);
        var disk = bytes.Disk!;
        string url = relay.Register(new WebMedia(new Uri("https://origin.test/movie.mkv")), playbackBytes: bytes);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var block = new byte[128 * 1024];

        async Task<HttpResponseMessage> OpenAsync(long start)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new RangeHeaderValue(start, null);
            var response = await viewer.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            Check(response.StatusCode == HttpStatusCode.PartialContent &&
                response.Content.Headers.ContentRange is { } range && range.From == start &&
                range.To == data.Length - 1 && range.Length == data.Length, "seek response range");
            return response;
        }

        async Task VerifyAsync(HttpResponseMessage response, long start, long end)
        {
            var stream = await response.Content.ReadAsStreamAsync(ct);
            while (start < end)
            {
                int count = (int)Math.Min(end - start, block.Length);
                await stream.ReadExactlyAsync(block.AsMemory(0, count), ct);
                Check(block.AsSpan(0, count).SequenceEqual(data.AsSpan((int)start, count)),
                    $"wrong bytes at {start} after a seek");
                start += count;
            }
        }

        async Task WaitForQueueAsync(Func<bool> moved, string phase)
        {
            long deadline = Environment.TickCount64 + (long)Deadline.TotalMilliseconds;
            while (Environment.TickCount64 < deadline && !disk.Failed)
            {
                if (moved() && disk.ForwardBytes == disk.CapacityBytes)
                {
                    long written = disk.Written;
                    await Task.Delay(80, ct);
                    if (disk.Written == written && disk.ForwardBytes == disk.CapacityBytes) return;
                }
                await Task.Delay(20, ct);
            }
            throw new InvalidOperationException($"Disk prefetch stalled during {phase}. " +
                $"Generation {disk.Generation}, start {disk.Start}, consumed {disk.Consumed}, written {disk.Written}.");
        }

        // A demuxer can leave its previous response open, with the relay
        // blocked writing to its socket and the disk queue full.
        using var original = await OpenAsync(0);
        await VerifyAsync(original, 0, 4096);
        await WaitForQueueAsync(() => disk.Consumed > 0 && disk.Written < seek, "initial read");
        long generation = disk.Generation;
        using (var probe = await RangeRequestAsync(viewer, url, data.Length - 8191, null))
        {
            await VerifyAsync(probe, data.Length - 8191, data.Length);
            Check(disk.Generation == generation && disk.Start == 0 && disk.Written < seek,
                "a short index probe replaced the playback queue");
        }

        using var moved = await OpenAsync(seek);
        await VerifyAsync(moved, seek, seek + 4 * mib);
        await WaitForQueueAsync(() => disk.Generation > generation && disk.Start >= seek, "out-of-cache seek");
        generation = disk.Generation;
        long edge = disk.Written;
        Check(disk.Copy(edge - block.Length, block) == block.Length &&
            block.AsSpan().SequenceEqual(data.AsSpan((int)edge - block.Length, block.Length)), "new disk tail contents");
        await VerifyAsync(moved, seek + 4 * mib, edge + 1);
        await WaitForQueueAsync(() => disk.Written > edge, "continued read after seek");

        // Keep both earlier responses open. This time seek into committed
        // data and make sure the relay requests only the missing tail.
        edge = disk.Written;
        long cached = edge - 4 * mib + 71;
        int before = requests.Count;
        using var hit = await OpenAsync(cached);
        await VerifyAsync(hit, cached, data.Length);
        Check(disk.Generation == generation && disk.Written == data.Length &&
            requests.Skip(before).FirstOrDefault(-1) == edge, "cached seek re-downloaded committed bytes");
        Console.WriteLine("PASS  Disk prefetch across overlapping seeks, short probes and cached range reuse.");
    }
}
