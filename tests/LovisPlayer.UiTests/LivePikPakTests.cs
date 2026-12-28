using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using LovisPlayer.Core;
using LovisPlayer.Desktop.Services;
using LovisPlayer.Playback;

namespace LovisPlayer.UiTests;

// Explicit opt-in only. Redirect three lines on stdin: zero-based PikPak account
// index, file ID (blank picks one video), and number of connections (1..8).
// Never print a path, URL, ID, response header value, digest or exception message.
internal static class LivePikPakTests
{
    private const int MiB = 1024 * 1024;

    public static async Task<int> RunAsync(string[] args)
    {
        string stage = "input";
        try
        {
            if (args is not (["--live-pikpak"] or ["--live-pikpak", "--probe"]) ||
                !Console.IsInputRedirected || !int.TryParse(Console.ReadLine(), out int index) || index < 0 ||
                Console.ReadLine() is not { } id || id.Length > 512 || id.Any(char.IsControl) ||
                !int.TryParse(Console.ReadLine(), out int threads) || threads is < 1 or > 8)
                throw new InvalidDataException();

            stage = "close-player-and-other-probes";
            using var guard = new Mutex(false, @"Local\LovisPlayer.LivePikPakTests", out bool first);
            var players = Process.GetProcessesByName("LovisPlayer");
            foreach (var player in players) player.Dispose();
            if (!first || players.Length != 0) throw new InvalidOperationException();

            // A server may rotate refresh tokens. Let the desktop service persist
            // the rotation on the original source. Never clone or edit the source.
            stage = "profile";
            using var app = new PlayerServices();
            if (app.Store.LoadWarning != null) throw new InvalidDataException();
            int saveFailed = 0;
            app.Notification += _ => Interlocked.Exchange(ref saveFailed, 1);
            var source = app.Settings.Sources.Where(s => s.Kind == SourceKind.PikPak).ElementAtOrDefault(index);
            if (source == null || string.IsNullOrWhiteSpace(source.Secret)) throw new InvalidDataException();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(150));
            var ct = timeout.Token;
            stage = "select";
            string path = await ChooseAsync(app, source, id, ct);
            stage = "resolve";
            var file = await app.Files.ResolveAsync(source, path, ct);
            stage = "authorization-save";
            if (Volatile.Read(ref saveFailed) != 0) throw new IOException();
            stage = "probe";
            if (args.Length == 2) await ProbeAsync(file, threads, ct);
            else
            {
                stage = "compare";
                bool compared = await CompareAsync(file, threads, ct);
                stage = "playback";
                bool played = await PlayAsync(app, source, path, threads, ct);
                stage = "parallel-coverage";
                if (!compared || !played) throw new InvalidDataException();
            }
            stage = "authorization-save";
            if (Volatile.Read(ref saveFailed) != 0) throw new IOException();
            Console.WriteLine("PASS  PikPak live check");
            return 0;
        }
        catch (Exception ex)
        {
            int? status = ex switch
            {
                ServiceException service => (int?)service.Status,
                HttpRequestException http => (int?)http.StatusCode,
                _ => null
            };
            Console.Error.WriteLine($"FAIL  PikPak stage={stage} error={ex.GetType().Name} http={status ?? 0}");
            return 1;
        }
    }

    private static async Task<string> ChooseAsync(PlayerServices app, LibrarySource source, string id, CancellationToken ct)
    {
        if (id.Length > 0)
        {
            // The resolver uses the ID. No need to enumerate the drive or request a file name.
            string path = "/" + Endpoints.Escape(id) + ":video.bin";
            if (FileLibrary.PikPakFileId(path) != id) throw new InvalidDataException();
            return path;
        }
        foreach (var item in app.Settings.History)
            if (item.SourceId == source.Key && FileLibrary.IsVideoFile(item.ItemId)) return item.ItemId;

        var queue = new Queue<string>();
        queue.Enqueue("/");
        for (int i = 0; i < 6 && queue.TryDequeue(out string? folder); i++)
        {
            var items = await app.Files.BrowseAsync(source, folder, ct);
            var video = items.Where(e => e.IsPlayable && e.IsVideo && e.Size >= 64 * MiB)
                .OrderByDescending(e => Path.GetExtension(e.Name).ToLowerInvariant() is ".mkv" or ".mp4")
                .ThenBy(e => e.Size).FirstOrDefault();
            if (video != null) return video.Path;
            foreach (var child in items.Where(e => e.IsFolder).Take(5)) queue.Enqueue(child.Path);
        }
        throw new FileNotFoundException();
    }

    // No account/API headers, shared cookies or OS credentials on CDN requests.
    private static HttpClient Client(bool local)
    {
        var http = new HttpClient(new SocketsHttpHandler
        {
            UseCookies = false,
            UseProxy = !local,
            AllowAutoRedirect = !local,
            MaxAutomaticRedirections = 6,
            MaxResponseDrainSize = 0,
            ConnectTimeout = TimeSpan.FromSeconds(12)
        });
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"LovisPlayer/{Endpoints.ClientVersion}");
        return http;
    }

    private static async Task<HttpResponseMessage> OpenAsync(HttpClient client, string address,
        long start, int size, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Range = new RangeHeaderValue(start, start + size - 1);
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private static bool ExactRange(HttpResponseMessage response, long start, int size) =>
        response.StatusCode == HttpStatusCode.PartialContent &&
        response.Content.Headers.ContentRange is { From: long from, To: long to, Length: long total } range &&
        range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) &&
        from == start && to == start + size - 1 && total > to &&
        (response.Content.Headers.ContentLength is not long length || length == size);

    private static async Task<byte[]> ReadAsync(HttpResponseMessage response, int size, CancellationToken ct)
    {
        var data = new byte[size];
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        await stream.ReadExactlyAsync(data, ct);
        if (await stream.ReadAsync(data.AsMemory(0, 1), ct) != 0) throw new InvalidDataException();
        return data;
    }

    private static async Task ProbeAsync(FileResource file, int threads, CancellationToken ct)
    {
        const int size = 64 * 1024;
        using var http = Client(local: false);
        int active = 0;
        async Task<(int Status, long Total, bool Tag, bool Modified, bool Valid, int Overlap)> Probe(int i)
        {
            int overlap = Interlocked.Increment(ref active);
            try
            {
                long start = (long)i * size;
                using var response = await OpenAsync(http, file.Address, start, size, ct);
                var headers = response.Content.Headers;
                bool valid = ExactRange(response, start, size);
                if (valid) await ReadAsync(response, size, ct);
                return ((int)response.StatusCode, headers.ContentRange?.Length ?? headers.ContentLength ?? 0,
                    response.Headers.ETag != null, headers.LastModified.HasValue, valid, overlap);
            }
            finally { Interlocked.Decrement(ref active); }
        }

        var timer = Stopwatch.StartNew();
        var parts = await Task.WhenAll(Enumerable.Range(0, threads).Select(Probe));
        bool valid = parts.All(p => p.Valid && p.Total == parts[0].Total);
        Console.WriteLine($"Range status={string.Join(',', parts.Select(p => p.Status))} total={parts[0].Total} " +
            $"etag={parts.All(p => p.Tag)} lastModified={parts.All(p => p.Modified)} " +
            $"inFlight={parts.Max(p => p.Overlap)} valid={valid} elapsedMs={timer.ElapsedMilliseconds}");
        if (!valid) throw new InvalidDataException();
    }

    private static bool Report(int threads, int peak, int completed, bool fallback, string? reason)
    {
        Console.WriteLine($"threads={threads} parallelPeak={peak} completed={completed} " +
            $"fallback={fallback} reason={reason ?? "none"}");
        return !fallback && (threads == 1 ? peak == 0 && completed == 0 :
            peak >= 2 && peak <= threads && completed > 0);
    }

    private static async Task<bool> CompareAsync(FileResource file, int threads, CancellationToken ct)
    {
        const int size = 12 * MiB;
        using var http = Client(local: true);
        async Task<(byte[] Digest, bool Covered)> Measure(int count)
        {
            await using var relay = new MediaRelay();
            string route = relay.RegisterFile(file, playbackThreads: count);
            var timer = Stopwatch.StartNew();
            try
            {
                using var response = await OpenAsync(http, route, 0, size, ct);
                Console.Write($"Range http={(int)response.StatusCode} ");
                if (!ExactRange(response, 0, size)) throw new InvalidDataException();
                var data = await ReadAsync(response, size, ct);
                timer.Stop();
                Console.Write($"bytes={data.Length} elapsedMs={timer.ElapsedMilliseconds} " +
                    $"MiBps={size / timer.Elapsed.TotalSeconds / MiB:F2} ");
                return (SHA256.HashData(data), Report(count, relay.ParallelPeak, relay.ParallelCompleted,
                    relay.ParallelFallback, relay.ParallelReason));
            }
            catch
            {
                Report(count, relay.ParallelPeak, relay.ParallelCompleted, relay.ParallelFallback, relay.ParallelReason);
                throw;
            }
        }

        // The two readers share the same signed representation, never a socket or cached prefix.
        var single = await Measure(1);
        if (threads == 1) return single.Covered;
        var parallel = await Measure(threads);
        bool equal = single.Digest.AsSpan().SequenceEqual(parallel.Digest);
        Console.WriteLine($"sameBytes={equal}");
        if (!equal) throw new InvalidDataException();
        return single.Covered && parallel.Covered;
    }

    private static async Task<bool> PlayAsync(PlayerServices app, LibrarySource source, string path,
        int threads, CancellationToken ct)
    {
        var item = new PlayItem("PikPak", path, source) { IsTest = true, Restart = true };
        await using var media = new MediaSession(app, item);
        await media.PrepareAsync(ct, playbackThreads: threads);
        if (media.PlaybackThreads != threads || !new Uri(media.Address).IsLoopback) throw new InvalidDataException();
        await using var player = new MpvPlayer(0, new()
        {
            Mute = true,
            Volume = 0,
            Subtitles = false,
            BufferMb = 32,
            DiskCache = app.Settings.Player.DiskCache
        });
        int ended = 0;
        player.Ended += _ => Interlocked.Exchange(ref ended, 1);
        var timer = Stopwatch.StartNew();
        async Task<PlaybackSnapshot> Playing(long restarts, double target)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (Volatile.Read(ref ended) != 0) throw new EndOfStreamException();
                var state = player.Snapshot;
                media.Tick(state, timer.Elapsed.TotalSeconds);
                if (state is { Started: true, Seeking: false, Buffering: false, Paused: false } &&
                    state.RestartCount > restarts && state.Position >= target + 1.5)
                {
                    if (!state.Muted || !state.Tracks.Any(t => t.Type == "video" && t.Selected && !t.AlbumArt))
                        throw new InvalidDataException();
                    return state;
                }
                await Task.Delay(80, ct);
            }
        }

        bool covered;
        try
        {
            await player.LoadAsync(media.Address, 0, media.InitialTracks, ct);
            var before = await Playing(0, 0);
            long startup = timer.ElapsedMilliseconds;
            if (!before.Seekable || !double.IsFinite(before.Duration) || before.Duration < 15)
                throw new InvalidDataException();
            double target = Math.Floor(before.Duration * .65);
            long received = media.Received ?? 0;
            await player.CommandAsync("seek", target.ToString(CultureInfo.InvariantCulture), "absolute+exact").WaitAsync(ct);
            var after = await Playing(before.RestartCount, target);
            if (after.Position > target + 6 || media.Received is not > 0) throw new InvalidDataException();
            Console.WriteLine($"playing=True startupPlus1500Ms={startup} seekPlus1500Ms={timer.ElapsedMilliseconds - startup} " +
                $"postSeekBytes={media.Received - received}");
            await player.StopAsync().WaitAsync(ct);
        }
        finally
        {
            Console.Write($"mpv bytes={media.Received ?? 0} lastHttpError={media.LastHttpError ?? 0} ");
            covered = Report(threads, media.ParallelPeak, media.ParallelCompleted, media.ParallelFallback, media.ParallelReason);
        }
        return covered;
    }
}
