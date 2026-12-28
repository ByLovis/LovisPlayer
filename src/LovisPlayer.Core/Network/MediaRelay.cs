using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace LovisPlayer.Core;

/// <summary>Latest upstream status for a single registered resource. A relay failure uses 502 or 504.</summary>
public sealed class RelayResponseInfo
{
    private int _status;
    public int? Status => Volatile.Read(ref _status) is > 0 and var code ? code : null;
    internal void Record(int status) => Volatile.Write(ref _status, status);
}

/// <summary>
/// Short-lived, IPv4 loopback-only media bridge. mpv gets an opaque URL, never the account's
/// HTTP headers. Only registered resource paths are accepted. No directory or forward proxy.
/// </summary>
public sealed partial class MediaRelay : IAsyncDisposable
{
    private const int MaxHeader = 16384;
    private const int MaxPlaylist = 8 * 1024 * 1024;
    private const int MaxFiles = 65536;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _connections = new(16);
    // Root registrations remain valid for the session. Only derived playlist entries can be evicted.
    private readonly record struct FileEntry(WebMedia Source, bool Subtitle, RenewableLink? Link = null,
        RelayResponseInfo? Response = null, PlaybackCapture? Capture = null, int Threads = 1, DiskRequest? Request = null);
    private readonly Dictionary<string, FileEntry> _files = new(StringComparer.Ordinal);
    private readonly Dictionary<LinkKey, LinkedListNode<LinkEntry>> _derived = [];
    private readonly LinkedList<LinkEntry> _recent = new();
    private readonly record struct LinkKey(string Url, IReadOnlyDictionary<string, string>? Headers, bool Subtitle);
    private readonly record struct LinkEntry(LinkKey Key, string Path);
    private readonly object _disposeGate = new();
    private Task? _shutdown;
    private readonly ConcurrentDictionary<int, Task> _clients = new();
    private readonly HttpClient _http;
    private readonly bool _ownsClient;
    private readonly string _authority;
    private readonly Task _loop;
    private int _nextId;
    private int _disposed;
    private long _bytes;
    public long BytesSent => Interlocked.Read(ref _bytes);

    // Count upstream media payloads before downstream back-pressure. Rewritten
    // playlist URLs and sidecar downloads are not part of the video buffer.
    private long _mediaReceived;
    public long MediaBytesReceived => Interlocked.Read(ref _mediaReceived);
    private int _lastError;
    public int? LastError
    {
        get
        {
            int status = Volatile.Read(ref _lastError);
            return status > 0 ? status : null;
        }
    }

    /// <param name="http">If provided, use a client with auto-redirects, shared credentials and cookies disabled.</param>
    public MediaRelay(HttpClient? http = null)
    {
        _http = http ?? new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(12),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            MaxConnectionsPerServer = 16
        })
        { Timeout = Timeout.InfiniteTimeSpan };
        _ownsClient = http == null;
        _listener.Start(16);
        _authority = $"127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        _loop = ListenAsync(_stop.Token);
    }

    public string Register(WebMedia file, string? extension = null, bool subtitle = false, RelayResponseInfo? response = null,
        PlaybackBytes? playbackBytes = null, int playbackThreads = 1)
        => Register(file, extension, subtitle, null, response, playbackBytes, playbackThreads);

    // Each extraction owns its status and transient route. An auxiliary seek must not change
    // the active video's error or keep old registrations alive for an entire movie.
    public async Task<T> ReadTrackAsync<T>(WebMedia file, string? extension, RelayResponseInfo? response,
        Func<string, Task<T>> read)
    {
        string address = Register(file, extension, subtitle: true, response: response);
        try { return await read(address).ConfigureAwait(false); }
        finally
        {
            lock (_files) _files.Remove(new Uri(address).AbsolutePath);
        }
    }

    public string RegisterFile(FileResource resource, string? extension = null, bool subtitle = false, RelayResponseInfo? response = null,
        PlaybackBytes? playbackBytes = null, int playbackThreads = 1)
        => Register(new WebMedia(new Uri(resource.Address), resource.Headers), extension, subtitle, resource.Renew,
            response, playbackBytes, resource.Transcoded ? 1 : playbackThreads);

    private string Register(WebMedia file, string? extension, bool subtitle, Func<CancellationToken, Task<Uri>>? renew,
        RelayResponseInfo? response, PlaybackBytes? playbackBytes, int playbackThreads)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!Endpoints.IsWeb(file.Address) || file.Address.UserInfo.Length > 0)
            throw new InvalidDataException("媒体中转仅支持 HTTP 或 HTTPS。");
        // Copy each header set once. Equal URLs belonging to distinct sign-ins must never share a mapping.
        var headers = new Dictionary<string, string>(file.Headers, StringComparer.OrdinalIgnoreCase);
        var snapshot = new WebMedia(SourceLinks.WithoutEmbyToken(file.Address, headers), headers);
        var link = renew == null ? null : new RenewableLink(snapshot, renew);
        // Each capture is scoped to the explicitly registered main file. A separate
        // extraction of the same URL and derived HLS resources never inherit it.
        var capture = !subtitle && playbackBytes != null ? new PlaybackCapture(playbackBytes) : null;
        int threads = subtitle ? 1 : Math.Clamp(playbackThreads, 1, LibrarySource.MaxPlaybackThreads);
        lock (_files)
            return $"http://{_authority}{AddFile(new(snapshot, subtitle, link, response, capture, threads), extension)}";
    }

    // The player keeps its loopback URL and byte offset even when the signed upstream link expires.
    private sealed class RenewableLink(WebMedia initial, Func<CancellationToken, Task<Uri>> renew)
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private volatile WebMedia _current = initial;
        public WebMedia Current => _current;

        public async Task<WebMedia> RenewAsync(WebMedia rejected, CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_current != rejected) return _current;
                var uri = await renew(ct).ConfigureAwait(false);
                SourceLinks.CheckRedirect(rejected.Address, uri, rejected.Address, rejected.Headers);
                return _current = new WebMedia(uri);
            }
            finally { _gate.Release(); }
        }
    }

    private string AddFile(FileEntry entry, string? extension)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_files.Count >= MaxFiles)
        {
            if (_recent.Last is not { } old) throw new InvalidDataException("播放列表过长。");
            _files.Remove(old.Value.Path);
            _derived.Remove(old.Value.Key);
            _recent.RemoveLast();
        }
        extension = (extension ?? Path.GetExtension(entry.Source.Address.AbsolutePath)).TrimStart('.');
        if (extension.Length is < 1 or > 8 || !extension.All(char.IsAsciiLetterOrDigit)) extension = "bin";
        var path = "/" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24)) + "." + extension;
        _files.Add(path, entry);
        return path;
    }

    private string PlaylistLink(Uri uri, IReadOnlyDictionary<string, string>? headers, bool subtitle)
    {
        var key = new LinkKey(uri.AbsoluteUri, headers, subtitle);
        lock (_files)
        {
            if (_derived.TryGetValue(key, out var existing))
            {
                Touch(existing);
                return $"http://{_authority}{existing.Value.Path}";
            }
            string path = AddFile(new(new WebMedia(uri, headers), subtitle), null);
            _derived.Add(key, _recent.AddFirst(new LinkEntry(key, path)));
            return $"http://{_authority}{path}";
        }
    }

    private void Touch(LinkedListNode<LinkEntry> node)
    {
        _recent.Remove(node);
        _recent.AddFirst(node);
    }

    private FileEntry? Find(string path)
    {
        lock (_files)
        {
            if (!_files.TryGetValue(path, out var file)) return null;
            var source = file.Source;
            var key = new LinkKey(source.Address.AbsoluteUri, source.Headers.Count == 0 ? null : source.Headers, file.Subtitle);
            if (_derived.TryGetValue(key, out var entry)) Touch(entry);
            return file;
        }
    }

    private async Task ListenAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _connections.WaitAsync(ct).ConfigureAwait(false);
                TcpClient client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                int id = Interlocked.Increment(ref _nextId);
                var task = ServeAsync(client, id, ct);
                _clients.TryAdd(id, task);
                _ = task.ContinueWith(t =>
                {
                    _clients.TryRemove(id, out _);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task ServeAsync(TcpClient client, int id, CancellationToken stop)
    {
        using (client)
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            bool sent = false, subtitle = false;
            RelayResponseInfo? info = null;
            Task<bool>? disconnect = null;
            DiskRequest? request = null;
            try
            {
                var stream = client.GetStream();
                client.NoDelay = true;
                deadline.CancelAfter(TimeSpan.FromSeconds(8));
                var input = await ReadRequestAsync(stream, deadline.Token).ConfigureAwait(false);
                if (input == null || Find(input.Path) is not { Source: var file, Link: var link } entry)
                {
                    await FailAsync(stream, 404, deadline.Token).ConfigureAwait(false);
                    return;
                }
                subtitle = entry.Subtitle;
                info = entry.Response;
                deadline.CancelAfter(TimeSpan.FromSeconds(30));
                disconnect = WatchDisconnectAsync(stream, deadline);
                if (link != null) file = link.Current;
                if (!input.Head && entry.Capture is { Disk: not null } owner)
                {
                    request = new(id, input.Range?.Ranges.Single()?.To == null, deadline);
                    entry = entry with { Request = request };
                    if (await TryCachedAsync(owner, input, request).ConfigureAwait(false) is { } cached)
                    {
                        sent = true;
                        try { await ServeCachedAsync(entry, input, cached, stream, deadline).ConfigureAwait(false); }
                        finally { owner.ReleaseWriter(); }
                        return;
                    }
                }
                var promoted = Volatile.Read(ref _prefix);
                if (promoted?.IsPromoted(input, entry.Capture?.Disk) != true) promoted = null;
                if (promoted is { Invalidated: true })
                {
                    // This preloaded registration is no longer usable. Let the
                    // player request one fresh ticket instead of retrying it.
                    sent = true;
                    await FailAsync(stream, 410, deadline.Token).ConfigureAwait(false);
                    return;
                }
                if (!subtitle && Volatile.Read(ref _prefix) is { } prefix && prefix.Match(input) is { } hit)
                {
                    // Large hits can start playback before the first upstream byte. Defer the
                    // continuation until the decoder accepts the prefix so its socket cannot idle
                    // behind back-pressure. Validate tiny overlaps before committing any bytes.
                    bool checkFirst = hit.NeedsTail && hit.CachedEnd - hit.First < 256 * 1024;
                    using var first = checkFirst
                        ? await OpenRangeAsync(file, hit.Cache, hit.CachedEnd, hit.Last, deadline.Token).ConfigureAwait(false)
                        : null;
                    if (!checkFirst || first != null)
                    {
                        sent = true;
                        await ServePrefixAsync(hit, stream, deadline, entry.Capture).ConfigureAwait(false);
                        if (hit.NeedsTail)
                            await ForwardTailAsync(file, hit, first, stream, deadline, entry).ConfigureAwait(false);
                        return;
                    }
                }
                var fetched = await OpenAsync(_http, file, input.Head, input.Range, IsPlaylist(input.Path, ""), deadline.Token)
                    .ConfigureAwait(false);
                if (link != null && fetched.Response.StatusCode is HttpStatusCode.Unauthorized or
                    HttpStatusCode.Forbidden or HttpStatusCode.Gone)
                {
                    fetched.Response.Dispose();
                    file = await link.RenewAsync(file, deadline.Token).ConfigureAwait(false);
                    fetched = await OpenAsync(_http, file, input.Head, input.Range, IsPlaylist(input.Path, ""), deadline.Token)
                        .ConfigureAwait(false);
                }
                using var response = fetched.Response;
                int code = (int)response.StatusCode;
                info?.Record(code);
                if (!response.IsSuccessStatusCode)
                {
                    // A seek can skip over the promoted prefix entirely.
                    if (!input.Head && code is 401 or 403 or 404 or 410) promoted?.Invalidate();
                    if (!subtitle) Volatile.Write(ref _lastError, code);
                    sent = true;
                    await FailAsync(stream, code, deadline.Token, response.Content.Headers.ContentRange).ConfigureAwait(false);
                    return;
                }
                Uri actual = fetched.Address;
                var headers = response.Content.Headers;
                string mime = headers.ContentType?.MediaType ?? "application/octet-stream";
                bool m3u = fetched.Manifest;
                byte[]? manifest = null;
                if (m3u)
                {
                    mime = "application/vnd.apple.mpegurl";
                    code = 200;
                    if (!input.Head)
                    {
                        await response.Content.LoadIntoBufferAsync(MaxPlaylist, deadline.Token).ConfigureAwait(false);
                        string text = await response.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false);
                        manifest = Rewrite(text, file, actual, fetched.IncludeHeaders, subtitle, deadline.Token);
                    }
                }
                var reply = new StringBuilder($"HTTP/1.1 {code} {(code == 206 ? "Partial Content" : "OK")}\r\n")
                    .Append("Connection: close\r\nCache-Control: no-store\r\nContent-Type: ").Append(mime).Append("\r\n");
                long? length = m3u ? manifest?.LongLength : headers.ContentLength;
                if (length != null) reply.Append($"Content-Length: {length}\r\n");
                if (!m3u && headers.ContentRange != null) reply.Append($"Content-Range: {headers.ContentRange}\r\n");
                if (!m3u && (code == 206 || response.Headers.AcceptRanges.Contains("bytes")))
                    reply.Append("Accept-Ranges: bytes\r\n");
                sent = true;
                await stream.WriteAsync(Encoding.ASCII.GetBytes(reply.Append("\r\n").ToString()), deadline.Token).ConfigureAwait(false);
                if (input.Head) return;
                if (manifest != null)
                {
                    await stream.WriteAsync(manifest, deadline.Token).ConfigureAwait(false);
                    Interlocked.Add(ref _bytes, manifest.Length);
                    return;
                }
                var range = entry.Capture == null && entry.Threads == 1
                    ? null : MediaRange.Read(response, input.Range?.Ranges.Single());
                await ForwardPlaybackAsync(entry, response, range, stream, deadline).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // A seek or cancellation by the decoder closes the socket. Only upstream timeouts are 504s.
                if (stop.IsCancellationRequested || request is { Retired: true } ||
                    (deadline.IsCancellationRequested && disconnect != null && await disconnect.ConfigureAwait(false))) return;
                bool timeout = deadline.IsCancellationRequested || e is OperationCanceledException or TimeoutException ||
                    e.InnerException is TimeoutException;
                int code = timeout ? 504 : 502;
                if (!sent || timeout) info?.Record(code);
                if (!sent)
                {
                    if (!subtitle && !deadline.IsCancellationRequested) Volatile.Write(ref _lastError, code);
                    try { await FailAsync(client.GetStream(), code, stop).ConfigureAwait(false); }
                    catch (Exception err) when (err is IOException or SocketException or InvalidOperationException or OperationCanceledException) { }
                }
            }
            finally
            {
                if (disconnect != null)
                {
                    await deadline.CancelAsync().ConfigureAwait(false);
                    await disconnect.ConfigureAwait(false);
                }
                _connections.Release();
            }
        }
    }

    // Only a complete response or a single, self-consistent byte range can
    // contribute bytes. A server ignoring Range and returning 200 starts at zero.
    private readonly record struct MediaRange(long First, long Last, long Total, string? ETag, DateTimeOffset? Modified)
    {
        public static MediaRange? Read(HttpResponseMessage response, RangeItemHeaderValue? request = null)
        {
            var headers = response.Content.Headers;
            string mime = headers.ContentType?.MediaType ?? "";
            if (mime.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase) ||
                mime.Equals("application/dash+xml", StringComparison.OrdinalIgnoreCase) ||
                headers.ContentEncoding.Any(e => !e.Equals("identity", StringComparison.OrdinalIgnoreCase))) return null;
            string? tag = response.Headers.ETag?.ToString();
            if (response.StatusCode == HttpStatusCode.OK && !headers.Contains("Content-Range") &&
                headers.ContentLength is long length && length > 0)
                return new(0, length - 1, length, tag, headers.LastModified);
            if (response.StatusCode == HttpStatusCode.PartialContent &&
                headers.ContentRange is { From: long from, To: long to, Length: long total } range &&
                range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) && from >= 0 && from <= to && to < total &&
                (headers.ContentLength is not long size || size == to + 1 - from))
            {
                if (request is { From: long first } && (from != first || request.To is long last && to > last) ||
                    request is { From: null, To: long suffix } && from != Math.Max(0, total - suffix)) return null;
                return new(from, to, total, tag, headers.LastModified);
            }
            return null;
        }

        public bool Matches(MediaRange other) => Total == other.Total &&
            (ETag == null || other.ETag == ETag) && (Modified == null || other.Modified == Modified);
    }

    private sealed class PlaybackCapture(PlaybackBytes bytes)
    {
        private readonly Lock _gate = new();
        private DiskRequest? _active;
        private int _latest;
        private MediaRange? _source;
        private bool _disabled;
        internal PlaybackDisk? Disk => bytes.Disk;
        internal readonly SemaphoreSlim Writer = new(1, 1);
        internal DiskSource? Cached { get; private set; }

        // One registered playback URL has one primary decoder. An open-ended
        // seek replaces its previous read even if the old socket is still open.
        // Finite probes must never cancel playback. Order by accept, not by
        // when the upstream server happens to finish sending HTTP headers.
        internal async ValueTask<bool> TakeWriterAsync(DiskRequest request)
        {
            var ct = request.Lifetime.Token;
            ct.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (request.Id < _latest) return false;
                if (request.Primary)
                {
                    _latest = request.Id;
                    if (_active is { } old)
                    {
                        old.Retired = true;
                        _ = old.Lifetime.CancelAsync();
                    }
                }
            }
            // The departing pump cancels and joins its producer before
            // releasing Writer. Begin must never race its last disk write.
            if (!await Writer.WaitAsync(request.Primary ? Timeout.Infinite : 0, ct).ConfigureAwait(false)) return false;
            lock (_gate)
            {
                if (request.Id >= _latest && !ct.IsCancellationRequested)
                {
                    _active = request;
                    return true;
                }
            }
            Writer.Release();
            ct.ThrowIfCancellationRequested();
            return false;
        }

        internal void ReleaseWriter()
        {
            lock (_gate) _active = null;
            Writer.Release();
        }

        internal bool Bind(DiskSource source)
        {
            lock (_gate)
            {
                if (!Accept(source.Range)) return false;
                Cached = source;
                return true;
            }
        }

        // Concurrent seeks can leave a previous response in flight. If the
        // representation changes, stop sharing rather than splice two versions.
        private bool Accept(MediaRange range)
        {
            if (_disabled) return false;
            if (_source is { } source && !source.Matches(range))
            {
                _disabled = true;
                bytes.Clear();
                return false;
            }
            _source = range;
            return true;
        }

        public void Store(MediaRange range, long offset, ReadOnlySpan<byte> data)
        {
            lock (_gate)
            {
                if (!Accept(range)) return;
                try { bytes.Store(offset, range.Total, data); }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    // This secondary consumer must never interrupt the playback socket.
                    _disabled = true;
                    bytes.Clear();
                }
            }
        }
    }

    private async Task<bool> ForwardBodyAsync(HttpResponseMessage response, Destination stream, bool subtitle,
        CancellationTokenSource deadline, PlaybackCapture? capture, MediaRange? range, long remaining = long.MaxValue)
    {
        // A paused decoder can exert back-pressure indefinitely. Only upstream reads have an idle timeout.
        using var source = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        return await ForwardStreamAsync(source, stream, subtitle, deadline, capture, range, remaining).ConfigureAwait(false);
    }

    private async Task<bool> ForwardStreamAsync(Stream source, Destination stream, bool subtitle,
        CancellationTokenSource deadline, PlaybackCapture? capture, MediaRange? range, long remaining)
    {
        long offset = range?.First ?? 0;
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            while (remaining > 0)
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(45));
                var block = buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining));
                int read = await source.ReadAsync(block, deadline.Token).ConfigureAwait(false);
                if (read == 0) break;
                remaining -= read;
                if (!subtitle) Interlocked.Add(ref _mediaReceived, read);
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                await stream.WriteAsync(buffer.AsMemory(0, read), deadline.Token).ConfigureAwait(false);
                if (capture != null && range is { } part)
                {
                    if (read > part.Last + 1 - offset) { range = null; continue; }
                    capture.Store(part, offset, buffer.AsSpan(0, read));
                    offset += read;
                }
            }
            return remaining == 0;
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }

    // One GET or HEAD per socket. A seek closes the old socket while upstream may still be waiting
    // for data. Observe that disconnect without waiting for the next outgoing write or idle timer.
    private static async Task<bool> WatchDisconnectAsync(NetworkStream stream, CancellationTokenSource lifetime)
    {
        try { await stream.ReadAsync(new byte[1], lifetime.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
        catch (Exception e) when (e is SocketException or IOException or ObjectDisposedException) { }
        if (lifetime.IsCancellationRequested) return false;
        await lifetime.CancelAsync().ConfigureAwait(false);
        return true;
    }

    private sealed record Input(string Path, bool Head, RangeHeaderValue? Range);

    private async Task<Input?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        Memory<byte> header = new byte[MaxHeader];
        int offset = 0;
        while (offset < header.Length)
        {
            int n = await stream.ReadAsync(header[offset..], ct).ConfigureAwait(false);
            if (n == 0) return null;
            offset += n;
            if (header.Span[..offset].IndexOf("\r\n\r\n"u8) < 0) continue;
            string[] lines = Encoding.ASCII.GetString(header.Span[..offset]).Split("\r\n");
            string[] first = lines[0].Split(' ');
            if (first is not ["GET" or "HEAD", _, "HTTP/1.1" or "HTTP/1.0"]) return null;
            string? host = null;
            RangeHeaderValue? range = null;
            foreach (var line in lines.Skip(1))
            {
                if (line.Length == 0) break;
                int colon = line.IndexOf(':');
                if (colon <= 0) return null;
                var value = line[(colon + 1)..].Trim();
                switch (line[..colon].ToLowerInvariant())
                {
                    case "host": if (host != null) return null; host = value; break;
                    case "range":
                        if (range != null || !RangeHeaderValue.TryParse(value, out range) ||
                            !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) || range.Ranges.Count != 1)
                            return null;
                        break;
                    case "origin" or "transfer-encoding": return null;
                }
            }
            return host == _authority ? new(first[1], first[0] == "HEAD", range) : null;
        }
        return null;
    }

    // The supplied HttpClient must have redirects disabled. Credentials stay on their issuing origin.
    internal static async Task<HttpResponseMessage> FetchAsync(HttpClient http, WebMedia file, bool head,
        RangeHeaderValue? range, CancellationToken ct) =>
        (await OpenAsync(http, file, head, range, false, ct).ConfigureAwait(false)).Response;

    private static async Task<(HttpResponseMessage Response, Uri Address, bool Manifest, bool IncludeHeaders)> OpenAsync(
        HttpClient http, WebMedia file, bool head, RangeHeaderValue? range, bool manifest, CancellationToken ct,
        bool speculative = false, RangeConditionHeaderValue? validator = null)
    {
        Uri uri = SourceLinks.WithoutEmbyToken(file.Address, file.Headers);
        bool includeHeaders = file.Headers.Count > 0;
        int redirects = 0;
        while (true)
        {
            if (!Endpoints.IsWeb(uri) || uri.UserInfo.Length != 0)
                throw new InvalidDataException("服务返回了无效的媒体地址。");
            using var request = new HttpRequestMessage(head ? HttpMethod.Head : HttpMethod.Get, uri);
            if (includeHeaders)
                foreach (var (key, value) in file.Headers) request.Headers.Add(key, value);
            if (request.Headers.UserAgent.Count == 0) request.Headers.UserAgent.ParseAdd($"LovisPlayer/{Endpoints.ClientVersion}");
            manifest |= IsPlaylist(uri.AbsolutePath, "");
            if (manifest && speculative) throw new NotSupportedException();
            if (manifest) range = null;
            request.Headers.Range = range;
            if (range != null && validator != null) request.Headers.IfRange = validator;
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Moved or HttpStatusCode.Redirect or HttpStatusCode.RedirectMethod
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect && response.Headers.Location is { } location)
            {
                response.Dispose();
                if (++redirects > 6) throw new InvalidDataException("重定向次数过多。");
                var next = new Uri(uri, location);
                SourceLinks.CheckRedirect(uri, next, file.Address, file.Headers);
                includeHeaders &= Endpoints.SameOrigin(uri, next);
                uri = Endpoints.SameOrigin(next, file.Address)
                    ? SourceLinks.WithoutEmbyToken(next, file.Headers) : next;
                continue;
            }

            manifest |= IsPlaylist(uri.AbsolutePath, response.Content.Headers.ContentType?.MediaType ?? "");
            if (!speculative && manifest && response.StatusCode == HttpStatusCode.PartialContent &&
                !Complete(response.Content.Headers.ContentRange))
            {
                // The origin may reveal HLS only via Content-Type. Rewriting a partial response would
                // silently discard segments. Retry once with no Range header against the final URL.
                response.Dispose();
                if (range == null) throw new InvalidDataException("上游只返回了部分播放列表。");
                range = null;
                continue;
            }
            return (response, uri, manifest, includeHeaders);
        }
    }

    private static bool Complete(ContentRangeHeaderValue? range) =>
        range is { From: 0, To: { } end, Length: { } length } && end == length - 1;

    private static bool IsPlaylist(string path, string mime) =>
        FileLibrary.IsPlaylist(path) || mime.Contains("mpegurl", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex("URI=\"([^\"]+)\"", RegexOptions.CultureInvariant, 200)]
    private static partial Regex UriAttribute();

    private static bool SubtitleRendition(ReadOnlySpan<char> line)
    {
        const string media = "#EXT-X-MEDIA:";
        if (!line.StartsWith(media, StringComparison.OrdinalIgnoreCase)) return false;
        // Attribute order is arbitrary. Commas inside NAME or URI are data.
        int from = media.Length;
        bool quoted = false;
        for (int i = from; i <= line.Length; i++)
        {
            if (i < line.Length && line[i] == '"') quoted = !quoted;
            if (i < line.Length && (quoted || line[i] != ',')) continue;
            if (line[from..i].Trim().Equals("TYPE=SUBTITLES", StringComparison.OrdinalIgnoreCase)) return true;
            from = i + 1;
        }
        return false;
    }

    private byte[] Rewrite(string playlist, WebMedia original, Uri actual, bool includeHeaders, bool subtitle, CancellationToken ct)
    {
        int available;
        lock (_files) available = MaxFiles - (_files.Count - _derived.Count);
        string Link(string value, bool caption)
        {
            if (--available < 0) throw new InvalidDataException("播放列表过长。");
            var uri = new Uri(actual, value);
            SourceLinks.CheckRedirect(actual, uri, original.Address, original.Headers);
            if (Endpoints.SameOrigin(uri, original.Address)) uri = SourceLinks.WithoutEmbyToken(uri, original.Headers);
            return PlaylistLink(uri, includeHeaders && Endpoints.SameOrigin(actual, uri) ? original.Headers : null, caption);
        }
        var output = new StringBuilder();
        using var lines = new StringReader(playlist);
        while (lines.ReadLine() is { } raw)
        {
            ct.ThrowIfCancellationRequested();
            string line = raw.Trim();
            if (line.StartsWith('#'))
            {
                bool caption = subtitle || SubtitleRendition(line);
                output.AppendLine(UriAttribute().Replace(line, m => "URI=\"" + Link(m.Groups[1].Value, caption) + "\""));
            }
            else if (line.Length > 0)
                output.AppendLine(Link(line, subtitle));
        }
        return Encoding.UTF8.GetBytes(output.ToString());
    }

    private static ValueTask FailAsync(NetworkStream stream, int status, CancellationToken ct, ContentRangeHeaderValue? range = null)
    {
        string more = range == null ? "" : $"Content-Range: {range}\r\n";
        return stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} Error\r\n{more}Connection: close\r\nContent-Length: 0\r\n\r\n"), ct);
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate) return new ValueTask(_shutdown ??= ShutdownAsync());
    }

    private async Task ShutdownAsync()
    {
        Volatile.Write(ref _disposed, 1);
        await _stop.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        if (_ownsClient) _http.Dispose();
        await _loop.ConfigureAwait(false);
        await Task.WhenAll(_clients.Values).ConfigureAwait(false);
        if (_preload != null)
        {
            try { await _preload.ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { /* Already observed by the owner. */ }
        }
        Interlocked.Exchange(ref _prefix, null)?.Dispose();
        lock (_files)
        {
            foreach (var entry in _files.Values) entry.Capture?.Disk?.Dispose();
            _files.Clear();
            _derived.Clear();
            _recent.Clear();
        }
        _parallelGate.Dispose();
        _connections.Dispose();
        _stop.Dispose();
    }
}
