using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using LovisPlayer.Core;
using LovisPlayer.Playback;

namespace LovisPlayer.Tests;

internal static partial class EngineTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(8);

    // All default checks run with vo=null and ao=null. The fixture and loopback endpoint are local.
    public static async Task RunAsync()
    {
        VerifyProfiles();
        PlaybackTelemetryTests.Run();
        using var sample = new TestMedia();
        await VerifyCommandsAsync(sample);
        await VerifyMediaRelayAsync(sample);
        await PikPakTests.RunAsync(sample.RangeSample());
        await VerifyCancellationAsync(sample);
        await VerifyLifetimeAsync(sample);
        Console.WriteLine("PASS  libmpv · local media, tracks, subtitles, seek, EOF, HTTP Range, canceled load and teardown");
    }

    private static void VerifyProfiles()
    {
        var hdr = new DisplayInfo { Detected = true, HdrEnabled = true, HdrSupported = true };
        var sdr = hdr with { HdrEnabled = false };
        static PlaybackProfile Profile(HdrMode mode) => new(new PlaybackOptions { Hdr = mode, PeakNits = 850 }, false);

        var automatic = Profile(HdrMode.Auto).Settings(hdr);
        Check(automatic["sub-pos"] == "96" && automatic["secondary-sub-pos"] == "0" &&
              automatic["sub-ass-override"] == "scale", "default primary and secondary subtitle placement");
        Check(automatic["target-colorspace-hint"] == "auto" && automatic["target-colorspace-hint-mode"] == "target" &&
              automatic["target-trc"] == "auto" && automatic["target-peak"] == "850", "HDR target profile");
        var source = Profile(HdrMode.Source).Settings(hdr);
        Check(source["target-colorspace-hint"] == "yes" && source["target-colorspace-hint-mode"] == "source" &&
              source["target-trc"] == "auto" && source["target-prim"] == "auto" && source["target-peak"] == "auto",
              "HDR source metadata");
        var linear = Profile(HdrMode.ScRgb).Settings(hdr);
        Check(linear["target-trc"] == "scrgb" && linear["target-peak"] == "850", "scRGB target profile");
        foreach (HdrMode mode in Enum.GetValues<HdrMode>())
        {
            var settings = Profile(mode).Settings(sdr);
            Check(settings["target-trc"] == "srgb" && settings["target-prim"] == "bt.709" &&
                  settings["target-colorspace-hint-mode"] == "target" && settings["target-peak"] == "auto",
                  $"SDR fallback for {mode}");
        }
        Check(Profile(HdrMode.ScRgb).Settings(new())["target-trc"] == "auto", "unknown desktop safety");
        Check(Profile(HdrMode.Sdr).Settings(hdr)["target-trc"] == "srgb", "explicit SDR on HDR desktop");
        var limited = new PlaybackProfile(new()
        {
            Speed = double.NaN,
            Volume = 200,
            BufferMb = -1,
            DiskCache = false,
            PeakNits = 50000,
            SubtitlePosition = -2,
            SecondarySubtitlePosition = 150
        }, false);
        var safe = limited.Settings(hdr);
        Check(safe["sub-pos"] == "0" && safe["secondary-sub-pos"] == "100", "keep both subtitle lanes inside the image");
        Check(safe["speed"] == "1" && safe["volume"] == "100" && safe["target-peak"] == "10000" &&
              safe["demuxer-max-bytes"] == "16MiB", "bounded settings");
    }

    private static async Task VerifyCommandsAsync(TestMedia sample)
    {
        await using var player = new MpvPlayer(0, new() { Volume = 42, Speed = 1.25 });
        var finished = new TaskCompletionSource<PlaybackEnd>(TaskCreationOptions.RunContinuationsAsynchronously);
        player.Ended += end => finished.TrySetResult(end);
        await player.LoadAsync(sample.Video, 1.75).WaitAsync(Limit);
        await player.SetAsync("pause", "yes");
        await Until(() => player.Snapshot is { Loaded: true, Started: true, Paused: true, Seeking: false, Position: >= 1.7 });
        var state = player.Snapshot;
        Check(state.Seekable && Math.Abs(state.Duration - 10) < .1, "duration or seekability");
        Check(state.Volume == 42 && state.Speed == 1.25, "initial volume or speed");
        await player.SetAsync("volume", "11");
        await Until(() => player.Snapshot.Volume == 11);
        await player.ApplyOptionsAsync(new() { Volume = 42, Speed = 1.25 });
        await Until(() => player.Snapshot.Volume == 42);
        Check(state.Tracks.Any(t => t is { Type: "video", Selected: true, FfmpegIndex: 0 }), "video metadata");
        Check(state.Diagnostics.Version.Contains("mpv", StringComparison.OrdinalIgnoreCase), "version");
        Check(await player.GetAsync("vo") == "null" && await player.GetAsync("ao") == "null", "headless outputs");
        Check(await player.GetAsync("tls-verify") == "yes", "TLS verification");
        Check(await player.GetAsync("unknown-lovis-property") == null, "unknown property");
        await Expect<MpvException>(() => player.SetAsync("unknown-lovis-property", "1"));
        await Expect<MpvException>(() => player.SelectEditionAsync(int.MaxValue));
        await Expect<MpvException>(() => player.CommandAsync("seek", "2\0", "absolute"));

        await player.CommandAsync("audio-add", sample.Audio, "select", "原声", "eng");
        await player.CommandAsync("sub-add", sample.Subtitles, "select", "简体中文字幕", "zho");
        await Until(() =>
            player.Snapshot.Tracks.Any(t => t is { Type: "audio", Selected: true, External: true, Title: "原声" }) &&
            player.Snapshot.Tracks.Any(t => t is { Type: "sub", Selected: true, External: true, Language: "zho" }));
        string? audio = await player.GetAsync("aid");
        string? sub = await player.GetAsync("sid");
        await player.SetAsync("sid", "no");
        await player.SetAsync("aid", "no");
        await Until(() => player.Snapshot.Tracks.All(t => t.Type == "video" || !t.Selected));
        await player.SetAsync("aid", audio!);
        await player.SetAsync("sid", sub!);
        await player.SetAsync("sub-delay", "0.5");
        await player.CommandAsync("seek", "4.5", "absolute+exact");
        await Until(() => player.Snapshot is { Seeking: false, Position: >= 4.4 and <= 4.6 });
        await Until(() => player.Snapshot.Tracks.Count(t => t.Selected) == 3);
        Check(await player.GetAsync("sub-text") == "Lovis 字幕", "external subtitles not decoded");
        await player.CommandAsync("sub-add", sample.Subtitles, "auto", "另一种语言", "eng");
        await Until(() => player.Snapshot.Tracks.Count(t => t.Type == "sub") == 2);
        var second = player.Snapshot.Tracks.Last(t => t.Type == "sub").Id;
        await player.SetAsync("secondary-sid", second.ToString());
        await Until(() => player.Snapshot.Tracks.Any(t => t.Secondary && t.Selected && t.Id == second));
        Check(player.Snapshot.Tracks.Single(t => t is { Type: "sub", Selected: true, Secondary: false }).Id.ToString() == sub, "primary subtitle lost");
        await player.ApplyOptionsAsync(new() { Subtitles = false, PlainTextAss = true });
        Check(await player.GetAsync("sub-ass-override") == "strip", "plain-text mode for fixed ASS positioning");
        Check(await player.GetAsync("sub-visibility") == "no" && await player.GetAsync("secondary-sub-visibility") == "no", "dual subtitle visibility");
        await player.SetAsync("secondary-sid", "no");
        await Until(() => player.Snapshot.Tracks.All(t => !t.Secondary));

        await player.ApplyOptionsAsync(new()
        {
            Hdr = HdrMode.Sdr,
            ToneMapping = "bt.2390",
            BufferMb = 72,
            Speed = 1.5,
            Volume = 18,
            Mute = true,
            SubtitleScale = 1.25,
            SubtitlePosition = 85,
            SecondarySubtitlePosition = 22,
            SubtitleLanguages = "zho,eng",
            AudioLanguages = "eng"
        });
        await Until(() => player.Snapshot is { Speed: 1.5, Volume: 18, Muted: true });
        Check(await player.GetAsync("target-trc") == "srgb" && await player.GetAsync("target-prim") == "bt.709", "SDR");
        Check(await player.GetAsync("tone-mapping") == "bt.2390", "tone mapper");
        Check((await player.GetAsync("sub-scale"))?.StartsWith("1.25", StringComparison.Ordinal) == true, "subtitle scale");
        Check((await player.GetAsync("sub-pos"))?.StartsWith("85", StringComparison.Ordinal) == true &&
              (await player.GetAsync("secondary-sub-pos"))?.StartsWith("22", StringComparison.Ordinal) == true &&
              await player.GetAsync("sub-ass-override") == "scale", "independent positions and restored ASS layout");
        Check(await player.GetAsync("alang") == "eng", "audio language");
        await player.ApplyOptionsAsync(new() { Speed = 2, Hdr = HdrMode.Auto });
        Check(await player.GetAsync("target-trc") == "auto", "automatic transfer reset");
        await player.RefreshDisplayAsync();

        await player.StopAsync();
        Check(!player.Snapshot.Loaded && !player.Snapshot.Started && !finished.Task.IsCompleted, "explicit stop emitted EOF");
        await Expect<MpvException>(() => player.LoadAsync(sample.Video + ".missing"));
        var bad = await Expect<MpvException>(() => player.LoadAsync("https://example.invalid/disc.iso?ticket=private"));
        Check(!bad.Message.Contains("private", StringComparison.Ordinal), "sensitive URL in exception");
        await Expect<MpvException>(() => player.LoadAsync("memory://not-a-file"));
        await player.LoadAsync(sample.Playlist).WaitAsync(Limit);
        Check(player.Snapshot.Loaded && player.Snapshot.Tracks.Count > 0, "single-item playlist redirect");
        await Expect<MpvException>(() => player.LoadAsync(sample.Multiple));
        await Until(() => !player.Snapshot.Loaded);
        Check(await player.GetAsync("playlist-count") == "0", "unexpected native playback queue");
        Check(!finished.Task.IsCompleted, "failed load emitted EOF");
        await player.LoadAsync(sample.Video, 9.2).WaitAsync(Limit);
        var result = await finished.Task.WaitAsync(Limit);
        Check(!result.IsError && result.LoadId > state.LoadId && !player.Snapshot.Loaded, "natural end");
    }

    private static async Task VerifyMediaRelayAsync(TestMedia sample)
    {
        var origin = new FixtureHandler(new Dictionary<string, byte[]> { ["video.y4m"] = sample.RangeSample() });
        using var http = new HttpClient(origin);
        await using var relay = new MediaRelay(http);
        await using var player = new MpvPlayer(0, new() { BufferMb = 16 });
        string address = relay.Register(FixtureHandler.File("video.y4m"));
        await player.LoadAsync(address).WaitAsync(Limit);
        Check(player.Snapshot.Seekable && Math.Abs(player.Snapshot.Duration - 16) < .1, "HTTP seekability");
        // The first transport timestamp can briefly trail the displayed frame while the
        // decoder fills its queue. Wait for a complete sample, using one immutable snapshot.
        await Until(() => player.Snapshot is { Started: true, Cache: { Bytes: > 0, Seconds: > 0, End: > 0 } } state &&
            state.Cache.BufferedUntil(state.Position, state.Duration) > state.Position);
        await player.CommandAsync("seek", "14.5", "absolute+exact");
        await Until(() => player.Snapshot.Position >= 14.4 && !player.Snapshot.Seeking);
        Check(origin.ResumedReads > 0 && relay.BytesSent > 0, "no HTTP byte range requested after seek");

        // This video has no audio and is twice the size of the native
        // demuxer queue. A disk-backed stream can still be fully cached.
        await player.StopAsync();
        var bytes = new PlaybackBytes(12, 48, preferDisk: true);
        var clock = new DiskBufferClock(bytes);
        try
        {
            string buffered = relay.Register(FixtureHandler.File("video.y4m"), playbackBytes: bytes);
            await player.LoadAsync(buffered).WaitAsync(Limit);
            await Until(() => player.Snapshot is { Started: true, Seeking: false } &&
                bytes.Disk is { Available: true, Length: > 0 } disk && disk.Written == disk.Length);
            var first = player.Snapshot;
            clock.Update(first);
            Check(clock.ThroughSeconds == first.Duration && clock.ProbeCount == 0,
                "a full disk cache must reach the end without an audio clock");
            int reads = origin.ResumedReads;
            await player.CommandAsync("seek", "12", "absolute+exact");
            await Until(() => player.Snapshot is { Position: >= 11.9, Seeking: false } current &&
                current.RestartCount > first.RestartCount);
            clock.Update(player.Snapshot);
            Check(clock.ThroughSeconds == first.Duration && origin.ResumedReads == reads,
                "an in-cache seek lost the endpoint or fetched the video again");
        }
        finally
        {
            await player.StopAsync();
            await clock.StopAsync();
            await bytes.CloseAsync();
        }
        Console.WriteLine("PASS  Full disk cache and in-cache seek on a video-only network stream.");
    }

    // Receives only injected HttpClient requests. No public network access is necessary for these checks.
    private sealed class FixtureHandler(IReadOnlyDictionary<string, byte[]> data) : HttpMessageHandler
    {
        private int _resumedReads;
        public int ResumedReads => Volatile.Read(ref _resumedReads);
        public static WebMedia File(string name) => new(new Uri("https://fixture.invalid/" + name),
            new Dictionary<string, string> { ["X-Lovis-Fixture"] = "offline" });

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (request.RequestUri?.Host != "fixture.invalid" ||
                !request.Headers.TryGetValues("X-Lovis-Fixture", out var auth) || auth.Single() != "offline")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            string path = request.RequestUri.AbsolutePath.TrimStart('/');
            if (!data.TryGetValue(path, out byte[]? bytes))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var range = request.Headers.Range?.Ranges.FirstOrDefault();
            int start = (int)(range?.From ?? 0);
            int end = (int)Math.Min(bytes.Length - 1, range?.To ?? long.MaxValue);
            if (start > end) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable));
            if (start > 0) Interlocked.Increment(ref _resumedReads);
            var response = new HttpResponseMessage(range == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(bytes, start, end - start + 1)
            };
            response.Headers.AcceptRanges.Add("bytes");
            if (range != null) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, bytes.Length);
            response.Content.Headers.ContentType = new MediaTypeHeaderValue(Path.GetExtension(path) switch
            {
                ".m3u8" => "application/vnd.apple.mpegurl",
                ".ts" => "video/mp2t",
                _ => "application/octet-stream"
            });
            return Task.FromResult(response);
        }
    }

    private static async Task VerifyCancellationAsync(TestMedia sample)
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        await using var player = new MpvPlayer(0, new());
        using var cts = new CancellationTokenSource();
        var loading = player.LoadAsync($"http://{server.LocalEndpoint}/pending.mp4", cancellationToken: cts.Token);
        using var stalled = await server.AcceptTcpClientAsync().WaitAsync(Limit);
        await cts.CancelAsync();
        await Expect<OperationCanceledException>(() => loading);
        // Keep the peer connected while loading another title. A blocking HTTP read must not pin the next load.
        await player.LoadAsync(sample.Video).WaitAsync(Limit);
        Check(player.Snapshot.Loaded, "replacement after a canceled network read");

        var replacements = Enumerable.Range(0, 12).Select(i => player.LoadAsync(sample.Video, i * .2)).ToArray();
        foreach (var pending in replacements[..^1])
        {
            try { await pending.WaitAsync(Limit); }
            catch (OperationCanceledException) { }
        }
        await replacements[^1].WaitAsync(Limit);
        await Until(() => player.Snapshot is { Loaded: true, Position: >= 2.1 });
        await player.StopAsync().WaitAsync(Limit);
    }

    private static async Task VerifyLifetimeAsync(TestMedia sample)
    {
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var player = new MpvPlayer(0, new());
        await Expect<OperationCanceledException>(() => player.LoadAsync(sample.Video, cancellationToken: canceled.Token));
        await player.LoadAsync(sample.Video).WaitAsync(Limit);
        var reads = Enumerable.Range(0, 200).Select(_ => player.GetAsync("duration")).ToArray();
        await Task.WhenAll(player.DisposeAsync().AsTask(), player.DisposeAsync().AsTask()).WaitAsync(Limit);
        foreach (var read in reads)
        {
            try { await read.WaitAsync(Limit); }
            catch (ObjectDisposedException) { }
        }
        await Expect<ObjectDisposedException>(() => player.GetAsync("duration"));
        await new MpvPlayer(0, new()).DisposeAsync().AsTask().WaitAsync(Limit);

        // Close a window during an outstanding network open, without first closing the remote socket.
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        await using var opening = new MpvPlayer(0, new());
        var open = opening.LoadAsync($"http://{server.LocalEndpoint}/busy.mp4");
        using var idle = await server.AcceptTcpClientAsync().WaitAsync(Limit);
        await opening.DisposeAsync().AsTask().WaitAsync(Limit);
        await Expect<OperationCanceledException>(() => open);

        // Repeat while a subtitle import is pending for an already playing file.
        await using var importing = new MpvPlayer(0, new());
        await importing.LoadAsync(sample.Video).WaitAsync(Limit);
        var subtitle = importing.CommandAsync("sub-add", $"http://{server.LocalEndpoint}/captions.srt", "select");
        using var held = await server.AcceptTcpClientAsync().WaitAsync(Limit);
        await importing.DisposeAsync().AsTask().WaitAsync(Limit);
        await Expect<ObjectDisposedException>(() => subtitle);
    }

    private static async Task Until(Func<bool> ready, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        long start = Stopwatch.GetTimestamp();
        while (!ready())
        {
            if (Stopwatch.GetElapsedTime(start) > Limit)
                throw new TimeoutException($"Playback state did not converge at EngineTests.cs line {line}");
            await Task.Delay(15);
        }
    }

    private static async Task<T> Expect<T>(Func<Task> action) where T : Exception
    {
        try { await action().WaitAsync(Limit); }
        catch (T error) { return error; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException($"Playback regression: {message}");
    }

    private sealed class TestMedia : IDisposable
    {
        private readonly string _folder = Directory.CreateTempSubdirectory("LovisPlayer.Tests-").FullName;
        public string Video => Path.Combine(_folder, "测试 01,$[A].y4m");
        public string Subtitles => Path.Combine(_folder, "captions.srt");
        public string Audio => Path.Combine(_folder, "silence.wav");
        public string Playlist => Path.Combine(_folder, "single.m3u8");
        public string Multiple => Path.Combine(_folder, "channels.m3u8");

        public byte[] RangeSample()
        {
            // A late seek goes beyond the test player's 16 MiB cache, requiring a new upstream range.
            ReadOnlySpan<byte> header = "YUV4MPEG2 W320 H180 F24:1 Ip A1:1 C420jpeg\n"u8;
            const int frame = 6 + 320 * 180 * 3 / 2;
            var bytes = new byte[header.Length + frame * 24 * 16];
            header.CopyTo(bytes);
            for (int i = header.Length; i < bytes.Length; i += frame) "FRAME\n"u8.CopyTo(bytes.AsSpan(i));
            return bytes;
        }

        public TestMedia()
        {
            // Plain 8-bit YUV frames and silent PCM keep default tests independent of ffmpeg.exe.
            using var data = File.Create(Video);
            data.Write("YUV4MPEG2 W16 H16 F24:1 Ip A1:1 C420jpeg\n"u8);
            var frame = new byte[384];
            frame.AsSpan(256).Fill(128);
            for (int i = 0; i < 240; i++)
            {
                frame.AsSpan(0, 256).Fill((byte)i);
                data.Write("FRAME\n"u8);
                data.Write(frame);
            }

            File.WriteAllText(Playlist, $"#EXTM3U\n{Path.GetFileName(Video)}\n");
            File.WriteAllText(Multiple, $"#EXTM3U\n{Path.GetFileName(Video)}\n{Path.GetFileName(Audio)}\n");
            File.WriteAllText(Subtitles, "1\n00:00:00,010 --> 00:00:09,800\nLovis 字幕\n\n", new UTF8Encoding(true));
            using var wave = new BinaryWriter(File.Create(Audio));
            const int bytes = 8000 * 2 * 10;
            wave.Write("RIFF"u8);
            wave.Write(bytes + 36);
            wave.Write("WAVEfmt "u8);
            wave.Write(16);
            wave.Write((short)1);
            wave.Write((short)1);
            wave.Write(8000);
            wave.Write(16000);
            wave.Write((short)2);
            wave.Write((short)16);
            wave.Write("data"u8);
            wave.Write(bytes);
            wave.Write(new byte[bytes]);
        }

        public void Dispose()
        {
            File.Delete(Audio);
            File.Delete(Playlist);
            File.Delete(Multiple);
            File.Delete(Subtitles);
            File.Delete(Video);
            Directory.Delete(_folder);
        }
    }

    // Explicit opt-in only. See tools/Test-Playback.ps1 for synthetic fixture generation.
    public static Task RunGraphicsAsync(string fixtures) => RunWithHostAsync(fixtures, null);
    public static Task RunEnduranceAsync(string fixtures) =>
        RunWithHostAsync(fixtures, TimeSpan.FromSeconds(90)).WaitAsync(TimeSpan.FromSeconds(125));

    private static Task RunWithHostAsync(string fixtures, TimeSpan? endurance) => Task.Factory.StartNew(() =>
    {
        int width = endurance.HasValue ? 3840 : 640;
        int height = endurance.HasValue ? 2160 : 360;
        nint host = CreateWindowExW(0, "STATIC", "LovisPlayer graphics probe", 0x80000000, 10, 10, width, height, 0, 0, 0, 0);
        Check(host != 0, "cannot create a hidden video host");
        try
        {
            var before = DisplayInfo.ForWindow(host);
            Console.WriteLine($"  Desktop before probe: {before}");
            string directory = Path.GetFullPath(fixtures);
            Task testing = Task.Run(() => endurance is { } duration
                ? VerifyEnduranceAsync(host, directory, duration)
                : VerifyGraphicsAsync(host, directory));
            while (!testing.IsCompleted)
            {
                while (PeekMessageW(out var message, 0, 0, 0, 1)) DispatchMessageW(ref message);
                if (endurance.HasValue)
                    MsgWaitForMultipleObjectsEx(0, 0, 50, 0x04FF, 0x0004); // QS_ALLINPUT, MWMO_INPUTAVAILABLE
                else
                    Thread.Sleep(2);
            }
            var after = DisplayInfo.ForWindow(host);
            Console.WriteLine($"  Desktop after teardown: {after}");
            testing.GetAwaiter().GetResult();
            Check(before == after, "desktop color settings changed during probe");
            Console.WriteLine(endurance.HasValue ? "PASS  4K60 D3D11 endurance probe" : "PASS  D3D11 graphics probe");
        }
        finally { DestroyWindow(host); }
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static async Task VerifyEnduranceAsync(nint host, string directory, TimeSpan duration)
    {
        string clip = Path.Combine(directory, "synthetic-pq-100s.mkv");
        Check(Path.IsPathFullyQualified(clip) && !clip.StartsWith(@"\\", StringComparison.Ordinal) &&
              new DriveInfo(Path.GetPathRoot(clip)!).DriveType != DriveType.Network,
            "endurance requires a local fixture");
        Check(File.Exists(clip), "prepare the 100 s synthetic clip with tools/Test-Playback.ps1 -Endurance -FixturesOnly");
        const double mib = 1024 * 1024;
        using var process = Process.GetCurrentProcess();
        double baseline = process.PrivateMemorySize64 / mib;
        int baselineHandles = process.HandleCount;
        Console.WriteLine($"  Before playback · private {baseline:F1} MiB · {baselineHandles} handles");
        var startup = Stopwatch.StartNew();
        var player = new MpvPlayer(host, new() { Mute = true, Volume = 0, Speed = 1 });
        try
        {
            await player.SetAsync("sub-auto", "no").WaitAsync(Limit);
            await player.SetAsync("audio-file-auto", "no").WaitAsync(Limit);
            await player.LoadAsync(clip).WaitAsync(Limit);
            await Until(() => player.Snapshot is { Position: >= 0.5, Diagnostics.OutputColor.Length: > 0 });
            var start = player.Snapshot;
            var initial = start.Diagnostics;
            Console.WriteLine(initial);
            Check(start.Duration is > 99.9 and < 100.1 && start.Tracks.Count == 1 &&
                  start.Tracks[0].Type == "video", "expected a 100 s video-only clip");
            Check(initial.Renderer.Contains("gpu-next") && initial.Renderer.Contains("D3D11") &&
                  initial.Codec == "HEVC" && initial.Fps is > 59.9 and < 60.1 &&
                  initial.Resolution == "3840 × 2160" && initial.InputColor.Contains("PQ") &&
                  initial.InputColor.Contains("BT.2020"), "expected 4K60 HEVC PQ via gpu-next and D3D11");
            var viewport = await Task.WhenAll(player.GetAsync("osd-width"), player.GetAsync("osd-height")).WaitAsync(Limit);
            Console.WriteLine($"  Ready at 0.5 s in {startup.Elapsed.TotalMilliseconds:F0} ms · viewport {viewport[0]} × {viewport[1]}");
            Check(viewport is ["3840", "2160"], "expected an unscaled 4K viewport");

            // No forced GC or per-frame logging. Sample counters every 15 s and use the
            // immutable playhead for a cheap stall check between samples.
            var clock = Stopwatch.StartNew();
            double next = 0, lastTime = 0, lastPosition = start.Position, lastMovement = 0;
            double peak = 0, warm = 0, memory = 0;
            long drops = initial.DroppedFrames;
            var lastCpu = process.TotalProcessorTime;
            int decoderChanges = 0;
            string decoder = initial.Decoder;
            while (true)
            {
                var snapshot = player.Snapshot;
                double elapsed = clock.Elapsed.TotalSeconds;
                Check(snapshot.Loaded && !snapshot.Paused, "playback stopped before the end of the sample");
                if (snapshot.Position > lastPosition)
                {
                    lastPosition = snapshot.Position;
                    lastMovement = elapsed;
                }
                Check(elapsed - lastMovement < 5, "no progress for five seconds");
                if (elapsed >= next)
                {
                    var info = snapshot.Diagnostics;
                    if (info.Decoder != decoder)
                    {
                        decoderChanges++;
                        decoder = info.Decoder;
                    }
                    var stats = await Task.WhenAll(player.GetAsync("estimated-vf-fps"),
                        player.GetAsync("frame-drop-count"), player.GetAsync("decoder-frame-drop-count")).WaitAsync(Limit);
                    process.Refresh();
                    memory = process.PrivateMemorySize64 / mib;
                    peak = Math.Max(peak, memory);
                    if (next == 15) warm = memory;
                    var cpu = process.TotalProcessorTime;
                    double use = next == 0 ? 0 : (cpu - lastCpu).TotalSeconds / (elapsed - lastTime) / Environment.ProcessorCount;
                    string cpuText = next == 0 ? "n/a" : $"{use:P1}";
                    Console.WriteLine($"  t={elapsed,5:F1}s · position={snapshot.Position,6:F2}s · {decoder} · " +
                        $"vf-fps={stats[0] ?? "n/a"} · drops={info.DroppedFrames} (+{info.DroppedFrames - drops}, " +
                        $"VO={stats[1] ?? "n/a"}, decoder={stats[2] ?? "n/a"}) · private={memory:F1} MiB · " +
                        $"working set={process.WorkingSet64 / mib:F1} MiB · handles={process.HandleCount} · CPU={cpuText}");
                    lastCpu = cpu;
                    drops = info.DroppedFrames;
                    lastTime = elapsed;
                    if (elapsed >= duration.TotalSeconds) break;
                    next = Math.Min(next + 15, duration.TotalSeconds);
                }
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(next - elapsed, .02, .5)));
            }
            double advanced = lastPosition - start.Position;
            long steadyDrops = drops - initial.DroppedFrames;
            Console.WriteLine($"  Summary · {advanced:F2}s media in {lastTime:F2}s · speed={advanced / lastTime:F4}× · " +
                $"startup drops={initial.DroppedFrames} · steady drops={steadyDrops} " +
                $"({steadyDrops / (initial.Fps * advanced):P3} of expected frames) · decoder changes={decoderChanges}");
            Console.WriteLine($"  Private memory · sampled peak={peak:F1} MiB · " +
                (warm > 0 ? $"change from t=15s={memory - warm:+0.0;-0.0;0.0} MiB" : "no 15s baseline"));
            Check(Math.Abs(advanced - lastTime) <= 2, "playhead diverged from monotonic time");
        }
        finally
        {
            var teardown = Stopwatch.StartNew();
            try { await player.StopAsync().WaitAsync(TimeSpan.FromSeconds(4)); }
            finally { await player.DisposeAsync().AsTask().WaitAsync(Limit); }
            process.Refresh();
            Console.WriteLine($"  Stop and release={teardown.Elapsed.TotalMilliseconds:F0} ms · " +
                $"private={process.PrivateMemorySize64 / mib:F1} MiB · handles={process.HandleCount}");
        }
    }

    private static async Task VerifyGraphicsAsync(nint host, string directory)
    {
        var outputFailures = new List<string>();
        await using var player = new MpvPlayer(host, new() { Mute = true, Volume = 0 });
        foreach (var (source, transfer) in new[] { ("synthetic-pq.mkv", "PQ"), ("synthetic-hlg.mkv", "HLG") })
        {
            await player.LoadAsync(Path.Combine(directory, source)).WaitAsync(Limit);
            await Until(() => player.Snapshot.Position >= .6 && player.Snapshot.Diagnostics.OutputColor != "");
            var atStartup = player.Snapshot.Diagnostics.DroppedFrames;
            await Until(() => player.Snapshot.Position >= 2);
            await player.SetAsync("pause", "yes");
            await Until(() => player.Snapshot.Paused);
            await player.RefreshDisplayAsync();
            var info = player.Snapshot.Diagnostics;
            Console.WriteLine(info);
            Console.WriteLine($"  Frame drops by 0.6 s: {atStartup}, between 0.6 and 2 s: {info.DroppedFrames - atStartup}");
            Check(info.Renderer.Contains("gpu-next") && info.Renderer.Contains("D3D11"), "renderer");
            Check(info.InputColor.Contains(transfer) && info.InputColor.Contains("BT.2020"), "HDR transfer/primaries");
            Check(PlaybackFormats.Identify(player.Snapshot).Video == (transfer == "PQ" ? "HDR" : "HDR · HLG"),
                "HDR badge follows the decoded source");
            Check(info.Codec == "HEVC", "HEVC");
            if (transfer == "PQ")
                Check(info is { MasteringPeak: 1000, MaxCll: 1000, MaxFall: 400 }, "HDR10 mastering metadata");
            await VerifyColorOutputAsync(player, transfer, HdrMode.Auto, outputFailures);

            foreach (HdrMode mode in new[] { HdrMode.Source, HdrMode.ScRgb, HdrMode.Sdr, HdrMode.Auto })
            {
                double previous = player.Snapshot.Position;
                await player.ApplyOptionsAsync(new() { Volume = 0, Mute = true, Hdr = mode });
                // The first render may still target the old swap chain. Sample distinct natural frames
                // after the driver has had time to allocate and present the new one.
                await player.SetAsync("pause", "no");
                await Until(() => player.Snapshot is { Seeking: false, Paused: false } state && state.Position >= previous + .25);
                var playingTarget = await ReadTargetAsync(player);
                await Until(() => player.Snapshot.Position >= previous + .4);
                await player.SetAsync("pause", "yes");
                await Until(() => player.Snapshot.Paused);
                string? curve = await player.GetAsync("target-trc");
                if (info.Display is { Detected: true, HdrEnabled: false } || mode == HdrMode.Sdr)
                    Check(curve == "srgb", $"{mode} SDR fallback");
                if (info.Display.HdrEnabled && mode == HdrMode.ScRgb) Check(curve == "scrgb", "scRGB request");
                if (info.Display.HdrEnabled && mode == HdrMode.Source)
                    Check(await player.GetAsync("target-colorspace-hint-mode") == "source", "source metadata");
                await VerifyColorOutputAsync(player, transfer, mode, outputFailures, playingTarget);
            }
            await player.ApplyOptionsAsync(new() { Mute = true, Volume = 0, Decoder = DecoderMode.Software });
            await Until(() => player.Snapshot.Diagnostics.Decoder == "软件解码");
            double mark = player.Snapshot.Position;
            await player.SetAsync("pause", "no");
            await Until(() => player.Snapshot.Position > mark + .2);
            await player.SetAsync("pause", "yes");
            Check(await player.GetAsync("hwdec-current") is null or "no", "software decode switch");
            await player.ApplyOptionsAsync(new() { Mute = true, Volume = 0, Decoder = DecoderMode.Auto });
            await Until(() => player.Snapshot.Diagnostics.Decoder == info.Decoder);
        }

        await player.LoadAsync(Path.Combine(directory, "tracks.mkv")).WaitAsync(Limit);
        await Until(() => player.Snapshot.Position > .1);
        await player.SetAsync("pause", "yes");
        var tracks = player.Snapshot.Tracks;
        Console.WriteLine("  Audio output: " + player.Snapshot.Diagnostics.AudioOutput);
        Check(tracks.Count(t => t.Type == "audio") == 2 && tracks.Count(t => t.Type == "sub") == 2, "embedded tracks");
        foreach (var track in tracks.Where(t => t.Type is "audio" or "sub"))
        {
            await player.SetAsync(track.Type == "audio" ? "aid" : "sid", track.Id.ToString());
            await Until(() => player.Snapshot.Tracks.Any(t => t.Selected && t.Id == track.Id && t.Type == track.Type));
            Console.WriteLine($"  {track.Type} {track.Id}  {track.Label}");
        }

        if (File.Exists(Path.Combine(directory, @"Hls\index.m3u8")))
        {
            var files = Directory.GetFiles(Path.Combine(directory, "Hls"))
                .Where(f => Path.GetExtension(f) is ".m3u8" or ".ts")
                .ToDictionary(f => Path.GetFileName(f), File.ReadAllBytes);
            using var http = new HttpClient(new FixtureHandler(files));
            await using var relay = new MediaRelay(http);
            await player.LoadAsync(relay.Register(FixtureHandler.File("index.m3u8"))).WaitAsync(Limit);
            await Until(() => player.Snapshot.Position > .1);
            Check(player.Snapshot.Duration is > 5.7 and < 6.3 && player.Snapshot.Seekable, "HLS VOD");
            await player.CommandAsync("seek", "3.5", "absolute+exact");
            await Until(() => player.Snapshot.Position >= 3.4);
            Check(relay.BytesSent > 0 && relay.LastError == null, "relayed HLS credentials");
            await player.StopAsync();
            Console.WriteLine("  HLS via loopback relay · seek passed");
        }

        if (File.Exists(Path.Combine(directory, "bluray.iso")))
        {
            foreach (string item in new[] { "bluray.iso", @"Disc\BDMV\index.bdmv", @"Disc\BDMV", "Disc" })
            {
                await player.LoadAsync(Path.Combine(directory, item), 1).WaitAsync(Limit);
                await Until(() => player.Snapshot.Position >= .95);
                var state = player.Snapshot;
                Check(Math.Abs(state.Duration - 8) < .2 && state.Chapters.Count == 2 && state.Seekable, $"Blu-ray {item}");
                Console.WriteLine($"  {item}  {state.Duration:F1}s, {state.Chapters.Count} chapters");
            }
            var main = player.Snapshot.Editions.Single(e => e.Selected);
            var bonus = player.Snapshot.Editions.Single(e => !e.Selected);
            await player.SelectEditionAsync(bonus.Id).WaitAsync(Limit);
            Check(player.Snapshot.Editions.Single(e => e.Selected).Id == bonus.Id &&
                  Math.Abs(player.Snapshot.Duration - 4) < .2, "switch to Blu-ray bonus title");
            await player.SelectEditionAsync(main.Id).WaitAsync(Limit);
            Check(player.Snapshot.Editions.Single(e => e.Selected).Id == main.Id &&
                  Math.Abs(player.Snapshot.Duration - 8) < .2, "restore Blu-ray main title");
            Console.WriteLine($"  {main.Name} → {bonus.Name} → {main.Name}");
            await player.LoadAsync(Path.Combine(directory, @"Disc\BDMV\PLAYLIST\00001.mpls")).WaitAsync(Limit);
            Check(player.Snapshot.Editions.Single(e => e.Selected).Id == bonus.Id &&
                  Math.Abs(player.Snapshot.Duration - 4) < .2, "direct MPLS title");
            Console.WriteLine("  00001.mpls · direct title selection passed");
        }
        if (File.Exists(Path.Combine(directory, "dvd.iso")))
        {
            foreach (string item in new[] { "dvd.iso", @"DVD\VIDEO_TS\VIDEO_TS.IFO", @"DVD\VIDEO_TS", "DVD" })
            {
                await player.LoadAsync(Path.Combine(directory, item), 1).WaitAsync(Limit);
                await Until(() => player.Snapshot.Position >= .95);
                var state = player.Snapshot;
                Check(Math.Abs(state.Duration - 8) < .2 && state.Chapters.Count == 2 && state.Seekable, $"DVD {item}");
                Check(state.Editions.Count == 1 && state.Editions[0].Selected, "DVD titles");
                Console.WriteLine($"  {item}  {state.Duration:F1}s, {state.Chapters.Count} chapters");
            }
            await VerifyDvdEndAsync(player, directory);
        }
        await player.StopAsync();
        Check(outputFailures.Count == 0, string.Join(Environment.NewLine, outputFailures));
    }

    private static async Task VerifyDvdEndAsync(MpvPlayer player, string directory)
    {
        var events = new System.Collections.Concurrent.ConcurrentQueue<PlaybackEnd>();
        player.Ended += events.Enqueue;
        try
        {
            await player.LoadAsync(Path.Combine(directory, "dvd.iso"), 6).WaitAsync(Limit);
            long first = player.Snapshot.LoadId;
            await Until(() => player.Snapshot is { Position: >= 7.55, Seeking: false });
            await player.SetAsync("pause", "yes");
            await Until(() => player.Snapshot.Paused);
            await Task.Delay(1050);
            Check(player.Snapshot.Loaded && events.IsEmpty, "pausing near DVD end must not finish it");
            await player.SetAsync("pause", "no");
            await Until(() => !events.IsEmpty);
            Check(events.TryDequeue(out var end) && end.LoadId == first && !end.IsError &&
                player.Snapshot is { Loaded: false, Position: >= 7.90 }, "DVD must show its final frames and finish once");

            // The synthetic disc can request an indefinite final still. Replace the
            // item during that still. No provisional end may survive the switch.
            await player.LoadAsync(Path.Combine(directory, "DVD"), 6).WaitAsync(Limit);
            await Until(() => player.Snapshot.Position >= 7.90 || !player.Snapshot.Loaded);
            await Task.Delay(190);
            if (player.Snapshot.Loaded && await player.GetAsync("eof-reached") == "yes")
            {
                // Jump back while the authored final still is on screen. A pending
                // DVD end must be canceled even when the file and load ID are unchanged.
                await player.CommandAsync("seek", "2", "absolute+exact");
                await Until(() => player.Snapshot is { Seeking: false, Position: >= 1.9 and < 4 });
                await Task.Delay(1050);
                Check(player.Snapshot is { Loaded: true, Position: > 2.8 and < 6 } && events.IsEmpty,
                    "a late DVD end closed playback after seeking back");
                Console.WriteLine("  DVD · seek from held final frame to 2 seconds kept playing");
                await player.CommandAsync("seek", "7", "absolute+exact");
                await Until(() => player.Snapshot.Position >= 7.90 || !player.Snapshot.Loaded);
                await Task.Delay(190);
            }
            if (!player.Snapshot.Loaded)
                Check(events.TryDequeue(out var second) && !second.IsError && second.LoadId == player.Snapshot.LoadId,
                    "natural DVD folder end");
            await player.LoadAsync(Path.Combine(directory, "tracks.mkv")).WaitAsync(Limit);
            await Until(() => player.Snapshot.Position >= 1.3);
            Check(player.Snapshot.Loaded && events.IsEmpty, "a late DVD end affected the following video");
            Console.WriteLine("  DVD · pause near end, complete title including held final frame, replacement and no duplicate end");
        }
        finally { player.Ended -= events.Enqueue; }
    }

    // Read the VO's actual render target after presentation, independently from the requested option.
    // Test all modes even on a driver with an unexpected target so one run produces a complete report.
    private static async Task<(string Gamma, string Primary, string Pixel)> ReadTargetAsync(MpvPlayer player) =>
        (await player.GetAsync("video-target-params/gamma") ?? "",
         await player.GetAsync("video-target-params/primaries") ?? "",
         await player.GetAsync("video-target-params/pixelformat") ?? "");

    private static async Task VerifyColorOutputAsync(MpvPlayer player, string input, HdrMode mode,
        List<string> failures, (string Gamma, string Primary, string Pixel)? playingTarget = null)
    {
        var (gamma, primary, pixel) = await ReadTargetAsync(player);
        var info = player.Snapshot.Diagnostics;
        var display = info.Display;
        string report = $"{input} → {mode} → {gamma} / {primary} / {pixel}";
        Console.WriteLine($"  {report}  ·  UI {info.OutputColor}");
        if (playingTarget is { } playing && playing != (gamma, primary, pixel))
            failures.Add($"Unstable output: {playing} at +0.25s, {report} at +0.40s");
        if (!info.OutputColor.Contains(gamma, StringComparison.OrdinalIgnoreCase) ||
            !info.OutputColor.Contains(primary, StringComparison.OrdinalIgnoreCase) ||
            !info.OutputColor.Contains(pixel, StringComparison.OrdinalIgnoreCase))
            failures.Add($"Stale output in snapshot: {info.OutputColor} vs {report}");
        if (!display.Detected) return;
        bool linear = gamma is ("linear" or "scrgb") && pixel is ("rgba16hf" or "rgba16f");
        bool hdr10 = gamma == "pq" && primary == "bt.2020" && pixel is ("rgb10a2" or "rgb10_a2");
        bool sdr = gamma is ("gamma2.2" or "srgb" or "bt.1886") && primary == "bt.709";
        bool ok = !display.HdrEnabled || mode == HdrMode.Sdr ? sdr :
            mode == HdrMode.ScRgb ? linear : hdr10 || linear;
        if (!ok) failures.Add("Unexpected render target: " + report);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Hwnd;
        public uint Id;
        public nint WParam, LParam;
        public uint Time;
        public int X, Y;
        public uint Private;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateWindowExW(uint ex, string className, string name, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")]
    private static extern bool PeekMessageW(out Message message, nint hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")]
    private static extern nint DispatchMessageW(ref Message message);
    [DllImport("user32.dll")]
    private static extern uint MsgWaitForMultipleObjectsEx(uint count, nint handles, uint milliseconds, uint mask, uint flags);
}
