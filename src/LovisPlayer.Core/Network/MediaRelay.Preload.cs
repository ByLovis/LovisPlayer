using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;

namespace LovisPlayer.Core;

public sealed partial class MediaRelay
{
    // This store belongs to a single opaque registration, never to a URL, library or account.
    // Only committed bytes are published. A seek or an early handoff can safely read a snapshot
    // while the last cancellable write is in flight.
    private sealed class MediaPrefix(string path, long length, bool ranges, HttpResponseMessage response) : IDisposable
    {
        private long _written;
        private readonly string? _etag = response.Headers.ETag?.ToString();
        private readonly DateTimeOffset? _modified = response.Content.Headers.LastModified;
        private readonly Microsoft.Win32.SafeHandles.SafeFileHandle _file = File.OpenHandle(
            Path.Combine(Path.GetTempPath(), $"LovisPlayer-{Guid.NewGuid():N}.tmp"), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, FileOptions.Asynchronous | FileOptions.RandomAccess | FileOptions.DeleteOnClose);

        public long Length { get; } = length;
        public string Mime { get; } = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
        public long Written => Interlocked.Read(ref _written);
        private volatile bool _invalid;
        public long Available => !_invalid && (ranges || Written == Length) ? Written : 0;
        public bool Invalidated => _invalid;
        public void Invalidate() => _invalid = true;

        public async ValueTask AppendAsync(ReadOnlyMemory<byte> block, CancellationToken ct)
        {
            await RandomAccess.WriteAsync(_file, block, Written, ct).ConfigureAwait(false);
            Interlocked.Add(ref _written, block.Length);
        }

        public ValueTask<int> ReadAsync(Memory<byte> block, long offset, CancellationToken ct) =>
            RandomAccess.ReadAsync(_file, block, offset, ct);

        public bool MatchesValidators(HttpResponseMessage other) =>
            (_etag == null || other.Headers.ETag?.ToString() == _etag) &&
            (_modified == null || other.Content.Headers.LastModified == _modified);

        public PrefixHit? Match(Input input)
        {
            long available = Available;
            if (input.Path != path || available == 0) return null;
            var range = input.Range?.Ranges.Single();
            long first = range?.From ?? 0, last = Length - 1;
            if (range is { From: null, To: long suffix }) first = Math.Max(0, Length - suffix);
            else if (range?.To is long end) last = Math.Min(last, end);
            if (first >= Length)
                return available == Length ? new(this, input, first, last, available) : null;
            if (first >= available && !input.Head) return null;
            return new(this, input, first, last, Math.Min(available, last + 1));
        }

        public void Dispose() => _file.Dispose();
    }

    private sealed record PrefixHit(MediaPrefix Cache, Input Request, long First, long Last, long CachedEnd)
    {
        public long Remaining => Last + 1 - CachedEnd;
        public bool NeedsTail => !Request.Head && Remaining > 0;
    }

    private MediaPrefix? _prefix;
    private Task<long>? _preload;
    public long PreloadedBytes => Volatile.Read(ref _prefix)?.Available ?? 0;
    public bool PreloadRejected => Volatile.Read(ref _prefix)?.Invalidated == true;

    /// <summary>
    /// Read one bounded prefix of a previously registered file. A zero result means normal
    /// streaming should be used. Cancelling this operation never closes a promoted relay.
    /// </summary>
    public Task<long> PreloadAsync(string address, long budget, Func<bool>? defer = null, CancellationToken ct = default)
    {
        if (budget is <= 0 or > 2L * 1024 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(budget));
        lock (_disposeGate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (_preload != null) throw new InvalidOperationException("同一中转会话仅可预载一个视频。");
            var local = $"http://{_authority}";
            if (!address.StartsWith(local + "/", StringComparison.Ordinal)) return Task.FromResult(0L);
            string path = address[local.Length..];
            if (Find(path) is not { Subtitle: false, Source: var file } ||
                IsPlaylist(path, "") || IsPlaylist(file.Address.AbsolutePath, "")) return Task.FromResult(0L);
            // File creation, fast local servers and synchronous completions never run on the UI thread.
            return _preload = Task.Run(() => ReadPrefixAsync(file, path, budget, defer, ct));
        }
    }

    private sealed record Segment(HttpResponseMessage Response, long Last, long Total) : IDisposable
    {
        public void Dispose() => Response.Dispose();
    }

    // Some file servers cap a valid 206 (for example, to 1 MiB). Keep requesting only the
    // missing bytes. Refuse tiny non-final slices to bound request amplification.
    private Task<Segment?> OpenRangeAsync(WebMedia file, MediaPrefix? cache, long from, long to, CancellationToken ct) =>
        OpenRangeAsync(_http, file, cache, from, to, ct);

    private static async Task<Segment?> OpenRangeAsync(HttpClient http, WebMedia file, MediaPrefix? cache, long from,
        long to, CancellationToken ct)
    {
        HttpResponseMessage? response = null;
        try
        {
            var fetched = await OpenAsync(http, file, false, new RangeHeaderValue(from, to), false, ct, speculative: true)
                .ConfigureAwait(false);
            response = fetched.Response;
            var headers = response.Content.Headers;
            if (!fetched.Manifest && headers.ContentEncoding.All(e => e.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            {
                if (response.StatusCode == HttpStatusCode.PartialContent &&
                    headers.ContentRange is { From: long start, To: long end, Length: long total } range &&
                    range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) && start == from && end <= to && end < total &&
                    (end == to || end == total - 1 || end + 1 - start >= 64 * 1024) &&
                    (headers.ContentLength is not long size || size == end + 1 - start) &&
                    (cache == null || total == cache.Length && cache.MatchesValidators(response)))
                    return new(response, end, total);

                // A range-ignoring server is useful only when the entire file fits.
                if (cache == null && from == 0 && response.StatusCode == HttpStatusCode.OK &&
                    headers.ContentRange == null && headers.ContentLength is long length && length > 0 && length - 1 <= to)
                    return new(response, length - 1, length);
            }
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is IOException or HttpRequestException or NotSupportedException) { }
        catch
        {
            response?.Dispose();
            throw;
        }
        response?.Dispose();
        ct.ThrowIfCancellationRequested();
        // Never splice different representations. If playback already started from a large
        // prefix, close the incomplete response. A retry will bypass the stale copy.
        cache?.Invalidate();
        return null;
    }

    private async Task<long> ReadPrefixAsync(WebMedia file, string path, long budget, Func<bool>? defer, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        var token = deadline.Token;
        async ValueTask ReadyAsync()
        {
            token.ThrowIfCancellationRequested();
            if (defer?.Invoke() == true)
            {
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                do { await Task.Delay(160, token).ConfigureAwait(false); } while (defer());
            }
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
        }

        MediaPrefix? prefix = null;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            long target = budget;
            do
            {
                await ReadyAsync().ConfigureAwait(false);
                using var part = await OpenRangeAsync(file, prefix, prefix?.Written ?? 0, target - 1, token).ConfigureAwait(false);
                if (part == null) return 0;
                if (prefix == null)
                {
                    target = Math.Min(budget, part.Total);
                    prefix = new MediaPrefix(path, part.Total, part.Response.StatusCode == HttpStatusCode.PartialContent, part.Response);
                    Volatile.Write(ref _prefix, prefix);
                }
                using var source = await part.Response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                while (prefix.Written <= part.Last)
                {
                    await ReadyAsync().ConfigureAwait(false);
                    int count = (int)Math.Min(part.Last + 1 - prefix.Written, buffer.Length);
                    int read = await source.ReadAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    if (read == 0) throw new EndOfStreamException();
                    await prefix.AppendAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                }
            } while (prefix.Written < target);
            return prefix.Available;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private async Task ForwardTailAsync(WebMedia file, PrefixHit hit, Segment? first, NetworkStream stream, CancellationTokenSource deadline)
    {
        long offset = hit.CachedEnd;
        while (offset <= hit.Last)
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            using var next = first == null
                ? await OpenRangeAsync(file, hit.Cache, offset, hit.Last, deadline.Token).ConfigureAwait(false) : null;
            var part = first ?? next;
            first = null;
            if (part == null || !await ForwardBodyAsync(part.Response, stream, false, deadline, part.Last + 1 - offset)
                .ConfigureAwait(false)) return;
            offset = part.Last + 1;
        }
    }

    private async Task ServePrefixAsync(PrefixHit hit, NetworkStream stream, CancellationTokenSource deadline)
    {
        if (hit.First > hit.Last)
        {
            await FailAsync(stream, 416, deadline.Token, new ContentRangeHeaderValue(hit.Cache.Length)).ConfigureAwait(false);
            return;
        }
        bool partial = hit.Request.Range != null;
        var reply = new StringBuilder(partial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n")
            .Append("Connection: close\r\nCache-Control: no-store\r\nAccept-Ranges: bytes\r\nContent-Type: ")
            .Append(hit.Cache.Mime).Append("\r\nContent-Length: ").Append(hit.Last + 1 - hit.First).Append("\r\n");
        if (partial) reply.Append("Content-Range: ").Append(new ContentRangeHeaderValue(hit.First, hit.Last, hit.Cache.Length)).Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(reply.Append("\r\n").ToString()), deadline.Token).ConfigureAwait(false);
        if (hit.Request.Head) return;

        deadline.CancelAfter(Timeout.InfiniteTimeSpan);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            long offset = hit.First;
            while (offset < hit.CachedEnd)
            {
                int count = (int)Math.Min(hit.CachedEnd - offset, buffer.Length);
                int read = await hit.Cache.ReadAsync(buffer.AsMemory(0, count), offset, deadline.Token).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException();
                await stream.WriteAsync(buffer.AsMemory(0, read), deadline.Token).ConfigureAwait(false);
                Interlocked.Add(ref _bytes, read);
                offset += read;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
