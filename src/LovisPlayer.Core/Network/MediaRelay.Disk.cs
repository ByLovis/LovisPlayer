using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;

namespace LovisPlayer.Core;

public sealed partial class MediaRelay
{
    private sealed record DiskRequest(int Id, bool Primary, CancellationTokenSource Lifetime)
    {
        internal volatile bool Retired;
    }

    private sealed record DiskSource(MediaRange Range, string Mime, RangeConditionHeaderValue? Validator);
    private sealed record DiskHit(PlaybackDisk Disk, DiskSource Source, MediaRange Range, MediaPrefix? Promoted = null);

    // Both serial and parallel downloads have exactly one ordered writer.
    // Socket bytes must be counted on consumption, never when prefetched.
    private readonly record struct Destination(MediaRelay Relay, NetworkStream Socket, PlaybackDisk? Disk = null)
    {
        internal async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            if (Disk != null)
            {
                await Disk.AppendAsync(data, ct).ConfigureAwait(false);
                return;
            }
            await Socket.WriteAsync(data, ct).ConfigureAwait(false);
            Interlocked.Add(ref Relay._bytes, data.Length);
        }
    }

    private async Task ForwardPlaybackAsync(FileEntry entry, HttpResponseMessage response, MediaRange? range,
        NetworkStream output, CancellationTokenSource lifetime)
    {
        // Small probes for container headers, trailers and indexes keep the
        // ordinary path and never reset the main file's playback window.
        if (entry.Capture is { Disk: { Failed: false } disk } owner && range is { } file &&
            file.Last - file.First + 1 >= 2 * PartBytes &&
            (response.StatusCode == HttpStatusCode.PartialContent || response.Headers.AcceptRanges.Contains("bytes")) &&
            entry.Request is { } request && await owner.TakeWriterAsync(request).ConfigureAwait(false))
        {
            try
            {
                var source = new DiskSource(file, response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream",
                    Validator(response));
                if (owner.Bind(source) && disk.Begin(file.First, file.Total, reuse: false))
                {
                    await PumpAsync(entry, response, new(disk, source, file), output, lifetime).ConfigureAwait(false);
                    return;
                }
            }
            finally { owner.ReleaseWriter(); }
        }
        await ForwardProducerAsync(entry, response, range, new(this, output), lifetime).ConfigureAwait(false);
    }

    // Reuse an already committed range on a seek. Take ownership before
    // preparing HTTP headers so the old producer cannot rotate its pages.
    private async ValueTask<DiskHit?> TryCachedAsync(PlaybackCapture owner, Input input, DiskRequest request)
    {
        if (input.Head || owner.Disk is not { Failed: false } disk) return null;
        var prefix = Volatile.Read(ref _prefix);
        if (!disk.Available && _preload?.IsCompleted == true && prefix?.Match(input) is { First: 0 } initial &&
            initial.CachedEnd >= 2 * PartBytes && owner.Writer.Wait(0))
        {
            try
            {
                if (owner.Bind(prefix.DiskSource)) prefix.Promote(disk);
            }
            finally { owner.Writer.Release(); }
        }
        if (!disk.Available) return null;
        var promoted = prefix?.IsPromoted(input, disk) == true ? prefix : null;
        if (promoted is { Invalidated: true }) return null;
        var range = input.Range?.Ranges.Single();
        long first = range?.From ?? 0;
        if (range is { From: null, To: long suffix }) first = Math.Max(0, disk.Length - suffix);
        long last = Math.Min(range?.From != null && range.To is long end ? end : long.MaxValue, disk.Length - 1);
        // A short seek can cross a promoted prefix boundary, e.g. a first
        // video packet split between the preloaded prefix and a short tail.
        // Fully cached short probes use MediaPrefix without moving the head.
        if (last < first || last - first + 1 < 2 * PartBytes && (promoted == null || last < disk.Written) ||
            !disk.Contains(first) ||
            !await owner.TakeWriterAsync(request).ConfigureAwait(false)) return null;
        bool success = false;
        try
        {
            if (promoted is { Invalidated: true } || owner.Cached is not { } source ||
                !disk.Begin(first, source.Range.Total, reuse: true)) return null;
            success = true;
            return new(disk, source, source.Range with { First = first, Last = last }, promoted);
        }
        finally { if (!success) owner.ReleaseWriter(); }
    }

    private async Task ServeCachedAsync(FileEntry entry, Input input, DiskHit hit, NetworkStream stream,
        CancellationTokenSource lifetime)
    {
        var file = hit.Range;
        bool partial = input.Range != null;
        var reply = new StringBuilder(partial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n")
            .Append("Connection: close\r\nCache-Control: no-store\r\nAccept-Ranges: bytes\r\nContent-Type: ")
            .Append(hit.Source.Mime).Append("\r\nContent-Length: ").Append(file.Last + 1 - file.First).Append("\r\n");
        if (partial) reply.Append("Content-Range: ").Append(new ContentRangeHeaderValue(file.First, file.Last, file.Total)).Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(reply.Append("\r\n").ToString()), lifetime.Token).ConfigureAwait(false);
        await PumpAsync(entry, null, hit, stream, lifetime).ConfigureAwait(false);
    }

    private async Task PumpAsync(FileEntry entry, HttpResponseMessage? original, DiskHit hit,
        NetworkStream stream, CancellationTokenSource lifetime)
    {
        lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
        using var writer = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var disk = hit.Disk;
        var file = hit.Range;
        var output = new Destination(this, stream, disk);
        async Task ProduceAsync()
        {
            // A server may close an idle connection while playback is
            // paused and the queue is full. Reopen at the committed tail
            // while the player can still consume its buffered data.
            try
            {
                bool first = original != null;
                while (disk.Available && !writer.IsCancellationRequested && disk.Written <= file.Last)
                {
                    long next = disk.Written;
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(writer.Token);
                    try
                    {
                        attempt.CancelAfter(TimeSpan.FromSeconds(30));
                        // Promoted episodes retain the preload contract: allow
                        // short valid 206s and reject expired or replaced URLs.
                        using var segment = hit.Promoted == null ? null : await OpenRangeAsync(entry.Source,
                            hit.Promoted, next, file.Last, attempt.Token).ConfigureAwait(false);
                        using var tail = first || hit.Promoted != null ? null : await OpenPartAsync(entry, file, next, file.Last,
                            hit.Source.Validator, attempt.Token, renew: true).ConfigureAwait(false);
                        var response = first ? original : segment?.Response ?? tail;
                        if (response == null) break;
                        if (segment != null && segment.Last < file.Last)
                            await ForwardBodyAsync(response, output, false, attempt, entry.Capture, segment.Range,
                                segment.Last - next + 1).ConfigureAwait(false);
                        else
                            await ForwardProducerAsync(entry, response, file with { First = next }, output, attempt)
                                .ConfigureAwait(false);
                    }
                    catch (Exception e) when (e is IOException or HttpRequestException or OperationCanceledException or
                        ObjectDisposedException or UnauthorizedAccessException)
                    {
                        // The next iteration is allowed only after progress.
                        // On permanent failure drain committed bytes first.
                    }
                    if (disk.Written - next < 64 * 1024) break;
                    first = false;
                }
            }
            finally
            {
                // A disconnect or seek is not a rejected ticket. A failed
                // disk can still use the normal serial fallback below.
                if (!writer.IsCancellationRequested && disk.Available && disk.Written <= file.Last)
                    hit.Promoted?.Invalidate();
                disk.EndWriting();
            }
        }

        // Before opening the tail, let the decoder accept the first bytes
        // from the adopted file. A cancelled probe need not start a download.
        Task? production = hit.Promoted == null ? ProduceAsync() : null;
        byte[] block = ArrayPool<byte>.Shared.Rent(128 * 1024);
        long offset = file.First;
        try
        {
            while (offset <= file.Last)
            {
                var buffer = block.AsMemory(0, (int)Math.Min(block.Length, file.Last + 1 - offset));
                int count = await disk.ReadAsync(buffer, lifetime.Token).ConfigureAwait(false);
                if (count == 0) break;
                await stream.WriteAsync(buffer[..count], lifetime.Token).ConfigureAwait(false);
                Interlocked.Add(ref _bytes, count);
                // A preloaded prefix can already be on disk before the first
                // decoder has received any container headers.
                if (original == null && offset < 2 * PartBytes)
                    entry.Capture?.Store(file, offset, buffer.Span[..count]);
                disk.CommitRead(count);
                offset += count;
                production ??= ProduceAsync();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(block);
            await writer.CancelAsync().ConfigureAwait(false);
            if (production != null) await production.ConfigureAwait(false);
        }
        lifetime.Token.ThrowIfCancellationRequested();
        if (offset <= file.Last && hit.Promoted is not { Invalidated: true })
        {
            // Disk exhaustion or upstream interruption: continue the same
            // HTTP response at the first byte the player has not received.
            await ResumeSingleAsync(entry, file, offset, hit.Source.Validator, new(this, stream), lifetime).ConfigureAwait(false);
        }
    }
}
