using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;

namespace LovisPlayer.Core;

public sealed partial class MediaRelay
{
    // A player session can have overlapping connections during a seek. Only one
    // may fan out. A second socket stays serial until the old one has drained.
    private const int PartBytes = 1024 * 1024;
    private readonly SemaphoreSlim _parallelGate = new(1, 1);
    private int _parallelActive, _parallelPeak, _parallelCompleted;
    private string? _parallelReason;
    public int ParallelPeak => Volatile.Read(ref _parallelPeak);
    public int ParallelCompleted => Volatile.Read(ref _parallelCompleted);
    public string? ParallelReason => Volatile.Read(ref _parallelReason);
    public bool ParallelFallback => ParallelReason != null;

    private void UseSingle(string reason) => Interlocked.CompareExchange(ref _parallelReason, reason, null);

    private void StartedPart()
    {
        int active = Interlocked.Increment(ref _parallelActive);
        int peak;
        while (active > (peak = ParallelPeak) && Interlocked.CompareExchange(ref _parallelPeak, active, peak) != peak) { }
    }

    private static RangeConditionHeaderValue? Validator(HttpResponseMessage response)
    {
        if (response.Headers.ETag is { IsWeak: false } tag) return new(tag);
        // Avoid accepting a coarse timestamp from a recently edited file.
        if (response.Headers.ETag == null && response.Content.Headers.LastModified is { } modified &&
            response.Headers.Date is { } date && date - modified >= TimeSpan.FromMinutes(1))
            return new(modified);
        return null;
    }

    private async Task ForwardPlaybackAsync(FileEntry entry, HttpResponseMessage response, MediaRange? range,
        NetworkStream output, CancellationTokenSource lifetime)
    {
        // During a seek the previous socket may still be retiring its requests.
        // Wait briefly for its slot without blocking independent small index reads.
        if (entry.Threads > 1 && !ParallelFallback && !entry.Subtitle &&
            (range == null || range.Value.Last - range.Value.First >= PartBytes) &&
            await _parallelGate.WaitAsync(250, lifetime.Token).ConfigureAwait(false))
        {
            try
            {
                lifetime.Token.ThrowIfCancellationRequested();
                var validator = Validator(response);
                if (range is not { } file || response.StatusCode != HttpStatusCode.PartialContent &&
                    !response.Headers.AcceptRanges.Contains("bytes")) UseSingle("RangeUnsupported");
                else if (entry.Link == null && validator == null) UseSingle("NoValidator");
                else if (!ParallelFallback)
                {
                    await ForwardParallelAsync(entry, response, file, validator, output, lifetime).ConfigureAwait(false);
                    return;
                }
            }
            finally { _parallelGate.Release(); }
        }
        await ForwardBodyAsync(response, output, entry.Subtitle, lifetime, entry.Capture, range).ConfigureAwait(false);
    }

    private sealed class Part(long offset, int length) : IDisposable
    {
        public long Offset { get; } = offset;
        public int Length { get; } = length;
        public byte[] Data { get; } = ArrayPool<byte>.Shared.Rent(length);
        public void Dispose() => ArrayPool<byte>.Shared.Return(Data);
    }

    // The original GET remains usable until the first independent range is
    // verified. Unsupported servers can continue it without a new seek or URL.
    private async Task ForwardParallelAsync(FileEntry entry, HttpResponseMessage original, MediaRange file,
        RangeConditionHeaderValue? validator, NetworkStream output, CancellationTokenSource lifetime)
    {
        var ct = lifetime.Token;
        using var batch = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var queue = new Queue<Task<Part?>>(entry.Threads);
        long offset = file.First, scheduled = file.First + PartBytes;
        void Schedule()
        {
            int length = (int)Math.Min(PartBytes, file.Last - scheduled + 1);
            queue.Enqueue(DownloadPartAsync(entry, file, scheduled, length, validator, batch.Token));
            scheduled += length;
        }
        async Task DrainAsync()
        {
            await batch.CancelAsync().ConfigureAwait(false);
            while (queue.TryDequeue(out var pending))
            {
                try { (await pending.ConfigureAwait(false))?.Dispose(); }
                catch (OperationCanceledException) when (batch.IsCancellationRequested) { }
            }
        }

        try
        {
            using var source = await original.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            StartedPart();
            try
            {
                // Start parallel reads immediately on authenticated PikPak files.
                // Other sources first prove that a second request is accepted.
                int initial = entry.Link != null || ParallelCompleted > 0 ? entry.Threads - 1 : 1;
                while (queue.Count < initial && scheduled <= file.Last) Schedule();
                if (!await ForwardStreamAsync(source, output, false, lifetime, entry.Capture, file, PartBytes)
                    .ConfigureAwait(false)) return;
                offset += PartBytes;
            }
            finally { Interlocked.Decrement(ref _parallelActive); }

            bool committed = false;
            while (queue.TryDequeue(out var pending))
            {
                using var part = await pending.ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (part == null)
                {
                    await DrainAsync().ConfigureAwait(false);
                    if (!committed)
                    {
                        await ForwardStreamAsync(source, output, false, lifetime, entry.Capture,
                            file with { First = offset }, file.Last - offset + 1).ConfigureAwait(false);
                    }
                    else await ResumeSingleAsync(entry, file, offset, validator, output, lifetime).ConfigureAwait(false);
                    return;
                }
                if (!committed)
                {
                    original.Dispose();
                    committed = true;
                }
                // Bound memory even if playback pauses indefinitely. Schedule
                // only when the ordered writer releases a slot.
                while (queue.Count + 1 < entry.Threads && scheduled <= file.Last && !ParallelFallback) Schedule();
                if (part.Offset != offset) throw new InvalidDataException("视频分段顺序异常。");
                await output.WriteAsync(part.Data.AsMemory(0, part.Length), ct).ConfigureAwait(false);
                Interlocked.Add(ref _bytes, part.Length);
                entry.Capture?.Store(file, offset, part.Data.AsSpan(0, part.Length));
                offset += part.Length;
                Interlocked.Increment(ref _parallelCompleted);
                if (scheduled <= file.Last && !ParallelFallback) Schedule();
            }
            if (offset <= file.Last)
                await ResumeSingleAsync(entry, file, offset, validator, output, lifetime).ConfigureAwait(false);
        }
        finally { await DrainAsync().ConfigureAwait(false); }
    }

    private async Task<Part?> DownloadPartAsync(FileEntry entry, MediaRange file, long from, int length,
        RangeConditionHeaderValue? validator, CancellationToken ct)
    {
        StartedPart();
        Part? part = null;
        try
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            idle.CancelAfter(TimeSpan.FromSeconds(30));
            using var response = await OpenPartAsync(entry, file, from, from + length - 1, validator, idle.Token)
                .ConfigureAwait(false);
            if (response == null) return null;
            using var input = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
            part = new Part(from, length);
            int filled = 0;
            while (filled < length)
            {
                idle.CancelAfter(TimeSpan.FromSeconds(45));
                int n = await input.ReadAsync(part.Data.AsMemory(filled, length - filled), idle.Token).ConfigureAwait(false);
                if (n == 0) throw new EndOfStreamException();
                Interlocked.Add(ref _mediaReceived, n);
                filled += n;
            }
            var ready = part;
            part = null;
            return ready;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (!ct.IsCancellationRequested) UseSingle(e is OperationCanceledException ? "Timeout" : "ReadFailed");
            return null;
        }
        finally
        {
            part?.Dispose();
            Interlocked.Decrement(ref _parallelActive);
        }
    }

    private async Task<HttpResponseMessage?> OpenPartAsync(FileEntry entry, MediaRange file, long from, long last,
        RangeConditionHeaderValue? validator, CancellationToken ct, bool renew = false)
    {
        var request = new RangeHeaderValue(from, last);
        var source = entry.Link?.Current ?? entry.Source;
        var fetched = await OpenAsync(_http, source, false, request, false, ct, speculative: true, validator: validator)
            .ConfigureAwait(false);
        if (renew && entry.Link != null && fetched.Response.StatusCode is HttpStatusCode.Unauthorized or
            HttpStatusCode.Forbidden or HttpStatusCode.Gone)
        {
            fetched.Response.Dispose();
            source = await entry.Link.RenewAsync(source, ct).ConfigureAwait(false);
            fetched = await OpenAsync(_http, source, false, request, false, ct, speculative: true, validator: validator)
                .ConfigureAwait(false);
        }
        var response = fetched.Response;
        if (!fetched.Manifest && response.StatusCode == HttpStatusCode.PartialContent &&
            MediaRange.Read(response, request.Ranges.Single()) is { } part &&
            part.Last == last && file.Matches(part)) return response;
        if (!ct.IsCancellationRequested)
            UseSingle(response.IsSuccessStatusCode ? "RangeMismatch" : $"HTTP{(int)response.StatusCode}");
        response.Dispose();
        return null;
    }

    // Headers and earlier bytes are already on the wire. Resume only at the
    // next uncommitted byte of the same representation. Otherwise close this
    // response and let the player's next normal request use the serial path.
    private async Task ResumeSingleAsync(FileEntry entry, MediaRange file, long offset, RangeConditionHeaderValue? validator,
        NetworkStream output, CancellationTokenSource lifetime)
    {
        if (offset > file.Last) return;
        lifetime.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await OpenPartAsync(entry, file, offset, file.Last, validator, lifetime.Token, renew: true)
            .ConfigureAwait(false);
        if (response != null)
            await ForwardBodyAsync(response, output, false, lifetime, entry.Capture, file with { First = offset },
                file.Last - offset + 1).ConfigureAwait(false);
    }
}
