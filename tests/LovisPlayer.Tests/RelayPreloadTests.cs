using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using LovisPlayer.Core;

namespace LovisPlayer.Tests;

public static partial class RelayTests
{
    private static async Task PreloadAsync(HttpClient viewer)
    {
        await using var cdn = new Origin();
        await using var origin = new Origin(cdn.Address);
        await using var relay = new MediaRelay();
        var source = new WebMedia(new Uri(origin.Address, "redirect"), Headers);
        string url = relay.Register(source, "mkv");
        string other = relay.Register(source, "mkv");
        string caption = relay.Register(source, "srt", subtitle: true);
        var file = Enumerable.Range(0, 256).Select(n => (byte)n).ToArray();

        Check(await relay.PreloadAsync(caption, 100) == 0 &&
            await relay.PreloadAsync(relay.Register(source, "m3u8"), 100) == 0 &&
            await relay.PreloadAsync("https://other.test/file", 100) == 0 &&
            await relay.PreloadAsync(url + "?bad", 100) == 0 && origin.Requests.Count == 0, "preload scope");
        Check(await relay.PreloadAsync(url, 100) == 100 && relay.PreloadedBytes == 100 &&
            origin.Requests.Single() == ("bytes=0-99", true) && cdn.Requests.Single() == ("bytes=0-99", false) &&
            relay.MediaBytesReceived == 0 && relay.BytesSent == 0, "bounded authorized prefix and isolated rate");
        using (var head = await viewer.SendAsync(new HttpRequestMessage(HttpMethod.Head, url)))
            Check(head.Content.Headers.ContentLength == file.Length && head.StatusCode == HttpStatusCode.OK &&
                head.Headers.AcceptRanges.Contains("bytes") && (await head.Content.ReadAsByteArrayAsync()).Length == 0, "cache HEAD");
        using (var hit = await RangeRequestAsync(viewer, url, 4, 99))
            Check(hit.StatusCode == HttpStatusCode.PartialContent &&
                hit.Content.Headers.ContentRange is { From: 4, To: 99, Length: 256 } &&
                (await hit.Content.ReadAsByteArrayAsync()).SequenceEqual(file[4..100]) &&
                origin.Requests.Count == 1 && relay.MediaBytesReceived == 0, "prefix hit");
        using (var result = await RangeRequestAsync(viewer, url, 80, 118))
            Check(result.StatusCode == HttpStatusCode.PartialContent && result.Content.Headers.ContentLength == 39 &&
                result.Content.Headers.ContentRange is { From: 80, To: 118, Length: 256 } &&
                (await result.Content.ReadAsByteArrayAsync()).SequenceEqual(file[80..119]) &&
                relay.MediaBytesReceived == 19 && cdn.Requests.Last() == ("bytes=100-118", false), "range over prefix boundary");
        using (var result = await RangeRequestAsync(viewer, url, null, 190))
            Check(result.Content.Headers.ContentRange is { From: 66, To: 255, Length: 256 } &&
                (await result.Content.ReadAsByteArrayAsync()).SequenceEqual(file[^190..]) &&
                cdn.Requests.Last() == ("bytes=100-255", false), "suffix spanning prefix");
        using (var direct = await RangeRequestAsync(viewer, url, 128, 158))
            Check((await direct.Content.ReadAsByteArrayAsync()).SequenceEqual(file[128..159]) &&
                cdn.Requests.Last() == ("bytes=128-158", false), "seek outside prefix");
        using (var result = await viewer.GetAsync(url))
            Check(result.StatusCode == HttpStatusCode.OK && result.Content.Headers.ContentRange == null &&
                result.Content.Headers.ContentLength == file.Length && (await result.Content.ReadAsByteArrayAsync()).SequenceEqual(file) &&
                cdn.Requests.Last() == ("bytes=100-255", false), "combined 200 response");
        using (var isolated = await RangeRequestAsync(viewer, other, 0, 3))
            Check((await isolated.Content.ReadAsByteArrayAsync()).SequenceEqual(file[..4]) &&
                cdn.Requests.Last() == ("bytes=0-3", false), "cache belongs to one explicit registration");
        Check(origin.Requests.All(r => r.Authorized) && cdn.Requests.All(r => !r.Authorized), "redirect credential isolation");
        await Task.WhenAll(Enumerable.Range(0, 12).Select(async i =>
        {
            using var read = await RangeRequestAsync(viewer, url, i, i + 43);
            Check((await read.Content.ReadAsByteArrayAsync()).SequenceEqual(file[i..(i + 44)]), "independent concurrent cache cursors");
        }));

        await PreloadFallbacksAsync(viewer);
        await DelayedTailAsync(viewer);
        await CappedRangesAsync(viewer);
        await PartialHandoffAsync(viewer);
        Console.WriteLine("PASS  Episode prefix cache, HTTP ranges, concurrent readers, redirects, stale validators and cancellation.");
    }

    private static async Task PartialHandoffAsync(HttpClient viewer)
    {
        const int committed = 384 * 1024;
        const int budget = 1024 * 1024;
        var data = Enumerable.Range(0, budget + 598).Select(i => (byte)(i % 197)).ToArray();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new ConcurrentQueue<(int From, int To)>();
        using var upstream = new HttpClient(new Handler(async (request, ct) =>
        {
            var range = request.Headers.Range!.Ranges.Single();
            int from = (int)range.From!.Value, end = (int)range.To!.Value;
            calls.Enqueue((from, end));
            if (from == 0) end = committed - 1;
            else if (end == budget - 1)
            {
                pending.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(data, from, end + 1 - from)
            };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, end, data.Length);
            return response;
        }));
        await using var relay = new MediaRelay(upstream);
        string url = relay.Register(new WebMedia(new Uri("https://origin.test/movie.mkv")));
        using var stop = new CancellationTokenSource(Deadline);
        var read = relay.PreloadAsync(url, budget, ct: stop.Token);
        await pending.Task.WaitAsync(Deadline);
        Check(relay.PreloadedBytes == committed, "only completed writes available before handoff");
        var cancel = stop.CancelAsync();
        var result = await viewer.GetByteArrayAsync(url);
        await cancel;
        try { await read.WaitAsync(Deadline); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Check(read.IsCanceled && result.SequenceEqual(data) && relay.MediaBytesReceived == data.Length - committed &&
            calls.SequenceEqual([(0, budget - 1), (committed, budget - 1), (committed, data.Length - 1)]),
            "early handoff consumes the committed prefix without a second request for its bytes");
    }

    private static async Task CappedRangesAsync(HttpClient viewer)
    {
        const int cap = 64 * 1024;
        const int budget = 5 * cap + 717;
        var data = Enumerable.Range(0, 9 * cap + 631).Select(i => (byte)(i % 239)).ToArray();
        var requests = new ConcurrentQueue<(int Start, int End)>();
        using var upstream = new HttpClient(new Handler((req, _) =>
        {
            var requested = req.Headers.Range!.Ranges.Single();
            int offset = (int)requested.From!.Value;
            int end = Math.Min(offset + cap - 1, (int)requested.To!.Value);
            requests.Enqueue((offset, end));
            var result = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(data, offset, end + 1 - offset)
            };
            result.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset, end, data.Length);
            return Task.FromResult(result);
        }));
        await using var relay = new MediaRelay(upstream);
        string url = relay.Register(new WebMedia(new Uri("https://origin.test/movie.mkv")));
        Check(await relay.PreloadAsync(url, budget) == budget && requests.Count == 6, "short 206 still fills budget");
        Check((await viewer.GetByteArrayAsync(url)).SequenceEqual(data) &&
            relay.MediaBytesReceived == data.Length - budget, "short 206 across the cached boundary");
        int next = 0;
        foreach (var (start, end) in requests)
        {
            Check(start == next && end >= start && end < data.Length, "continuous disjoint ranges");
            next = end + 1;
        }
        Check(next == data.Length, "each requested byte read once");
    }

    private static async Task DelayedTailAsync(HttpClient viewer)
    {
        const int limit = 512 * 1024;
        var data = Enumerable.Range(0, limit + 35).Select(i => (byte)(i % 251)).ToArray();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var upstream = new HttpClient(new Handler(async (req, ct) =>
        {
            var part = req.Headers.Range!.Ranges.Single();
            int offset = (int)part.From!.Value;
            if (offset != 0)
            {
                Check(offset == limit && part.To == data.Length - 1, "no repeated fetch of prefix");
                requested.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
            var result = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(data, offset, (int)part.To!.Value + 1 - offset)
            };
            result.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset, part.To.Value, data.Length);
            return result;
        }));
        await using var relay = new MediaRelay(upstream);
        string url = relay.Register(new WebMedia(new Uri("https://origin.test/movie.mkv")));
        Check(await relay.PreloadAsync(url, limit) == limit, "committed prefix length");
        using var deadline = new CancellationTokenSource(Deadline);
        using var get = new HttpRequestMessage(HttpMethod.Get, url);
        get.Headers.Range = new RangeHeaderValue(0, null);
        using var response = await viewer.SendAsync(get, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
        var result = new byte[data.Length];
        await stream.ReadExactlyAsync(result.AsMemory(0, limit), deadline.Token);
        await requested.Task.WaitAsync(deadline.Token);
        Check(!release.Task.IsCompleted && relay.MediaBytesReceived == 0 &&
            data.AsSpan(0, limit).SequenceEqual(result.AsSpan(0, limit)), "cache available before delayed tail");
        release.SetResult();
        await stream.ReadExactlyAsync(result.AsMemory(limit), deadline.Token);
        Check(data.SequenceEqual(result) && relay.MediaBytesReceived == 35, "no gap after delayed tail");
    }

    private static async Task PreloadFallbacksAsync(HttpClient viewer)
    {
        var source = new WebMedia(new Uri("https://origin.test/file"), Headers);
        var calls = new ConcurrentQueue<string?>();
        using var upstream = new HttpClient(new Handler((req, _) =>
        {
            calls.Enqueue(req.Headers.Range?.ToString());
            var part = req.Headers.Range?.Ranges.Single();
            bool first = calls.Count == 1;
            int firstByte = (int)(part?.From ?? 0), lastByte = (int)(part?.To ?? 127);
            var response = new HttpResponseMessage(part == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(Enumerable.Repeat(first ? (byte)1 : (byte)2, lastByte - firstByte + 1).ToArray())
            };
            if (part != null) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(firstByte, lastByte, 128);
            response.Headers.ETag = new EntityTagHeaderValue(first ? "\"one\"" : "\"two\"");
            return Task.FromResult(response);
        }));
        await using (var relay = new MediaRelay(upstream))
        {
            string url = relay.Register(source);
            Check(await relay.PreloadAsync(url, 25) == 25, "first representation");
            byte[] version = await viewer.GetByteArrayAsync(url);
            Check(version.Length == 128 && version.All(b => b == 2) &&
                calls.SequenceEqual(["bytes=0-24", "bytes=25-127", null]), "do not splice different versions");
            using var seek = await RangeRequestAsync(viewer, url, 1, 8);
            Check(relay.PreloadedBytes == 0 && (await seek.Content.ReadAsByteArrayAsync()).All(b => b == 2) &&
                calls.Last() == "bytes=1-8", "discard stale prefix on subsequent seeks");
        }

        using var whole = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage
        { Content = new ByteArrayContent(new byte[60]) })));
        await using (var relay = new MediaRelay(whole))
        {
            string url = relay.Register(source);
            Check(await relay.PreloadAsync(url, 59) == 0 && relay.PreloadedBytes == 0 &&
                (await viewer.GetByteArrayAsync(url)).Length == 60, "oversized range-ignoring response falls back");
        }
        await using (var relay = new MediaRelay(whole))
        {
            string url = relay.Register(source);
            Check(await relay.PreloadAsync(url, 60) == 60, "entire small file without ranges");
            using var outside = await RangeRequestAsync(viewer, url, 60, null);
            using var suffix = await RangeRequestAsync(viewer, url, null, 8);
            Check(outside.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable &&
                outside.Content.Headers.ContentRange is { Length: 60, From: null } &&
                suffix.Content.Headers.ContentRange is { Length: 60, From: 52, To: 59 } &&
                relay.MediaBytesReceived == 0, "cached 416 and suffix");
        }

        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var relay = new MediaRelay(whole))
        {
            var read = relay.PreloadAsync(relay.Register(source), 60, () => { paused.TrySetResult(); return true; });
            await paused.Task.WaitAsync(Deadline);
            Check(!read.IsCompleted && relay.PreloadedBytes == 0, "yield to the active stream");
            await relay.DisposeAsync().AsTask().WaitAsync(Deadline);
            Check(read.IsCanceled && relay.PreloadedBytes == 0, "closing cancels paused prefetch");
        }
    }
}
