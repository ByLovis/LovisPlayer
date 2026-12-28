using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Services;
using LovisPlayer.Playback;

namespace LovisPlayer.UiTests;

internal static partial class Program
{
    private static async Task LargeEmbyAsync(string modelPath, string mode)
    {
        const long mib = 1048576;
        int size = mode == "disk-quick" ? 256 : 8192;
        long limit = size * mib;
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        if (mode is not ("disk" or "disk-quick") || mode == "disk" && !SubtitleTranslationOptions.HasOpenAiKey)
            throw new TestFailure("Expected a supported cache mode and the configured translation service.");
        var source = JsonSerializer.Deserialize<LibrarySource>(Console.ReadLine() ?? "");
        if (source is not { Kind: SourceKind.Emby, Secret.Length: > 0, DeviceId.Length: > 0 } ||
            !Uri.TryCreate(source.Address, UriKind.Absolute, out var address) || address.Scheme != "https")
            throw new TestFailure("An authorized HTTPS Emby profile is required.");
        string item = Console.ReadLine()!, version = Console.ReadLine()!;
        int audioIndex = int.Parse(Console.ReadLine()!), subtitleIndex = int.Parse(Console.ReadLine()!);
        var root = Directory.CreateTempSubdirectory("LovisPlayer-large-");
        try
        {
            var calls = new LiveCalls(180);
            using var app = new PlayerServices(root.FullName, translationHttp: new(calls));
            app.Settings.DeviceId = source.DeviceId;
            app.Settings.KeepHistory = app.Settings.ReportProgress = app.Settings.Danmaku.Enabled = false;
            app.Settings.Player = new()
            {
                Mute = true,
                Volume = 0,
                Resume = false,
                AutoNext = false,
                BufferMb = size,
                DiskCache = true,
                Skip = SkipMode.Off
            };
            app.Settings.SpeechRecognition.CacheResults = false;
            app.Settings.SubtitleTranslation = new()
            {
                Endpoint = SubtitleTranslationOptions.OpenAiBase,
                TargetLanguage = "zh-CN",
                Concurrency = 3,
                IncludeContext = false
            };
            File.Copy(modelPath, Path.Combine(root.CreateSubdirectory("speech-models").FullName, "ggml-tiny.bin"));
            var entry = new PlayItem("Large media", item, source)
            {
                IsTest = true,
                Restart = true,
                Version = version,
                Streams = new(audioIndex, subtitleIndex)
            };
            var player = new PlayerWindow(app, [entry], 0)
            {
                Width = 1080,
                Height = 702,
                ShowActivated = false,
                ShowInTaskbar = false,
                WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000
            };
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.Closed += (_, _) => closed.TrySetResult();
            var watch = Stopwatch.StartNew();
            using var probe = new BufferPerformanceProbe(player);
            try
            {
                player.Show();
                var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
                var mpv = typeof(PlayerWindow).GetField("_mpv", flags)!;
                await Until(() => mpv.GetValue(player) != null);
                var engine = (MpvPlayer)mpv.GetValue(player)!;
                await Until(() => player.State.Started || ui.ErrorButtons.IsVisible || closed.Task.IsCompleted,
                    () => "Startup timed out.");
                var media = (MediaSession?)typeof(PlayerWindow).GetField("_session", flags)!.GetValue(player);
                if (media?.Ticket is not { Transcoding: false } ticket || media.Buffer is not { } raw ||
                    !player.State.Started || ticket.Source.Id != version)
                    throw new TestFailure($"Expected the selected direct version; relay status {media?.LastHttpError}.");
                long load = player.State.LoadId;
                if (await engine.GetAsync("demuxer-max-bytes") != (16 * mib).ToString() || raw.Disk is not { } disk || disk.CapacityBytes != limit)
                    throw new TestFailure("Lost 64-bit video budget.");
                Console.WriteLine($"  Started mode={mode}, file={raw.Length} bytes, duration={player.State.Duration:F3}s, threads={media.PlaybackThreads}, disk budget={disk.CapacityBytes / mib} MiB.");
                if (raw.Length <= limit || !player.State.Seekable)
                    throw new TestFailure("Expected a seekable file larger than the forward limit.");
                await Until(() => player.State.Tracks.Any(t => t.Type == "sub" && t.Selected &&
                    t.FfmpegIndex == subtitleIndex && !t.External) && player.State.Tracks.Any(t => t.Type == "audio" &&
                    t.Selected && t.FfmpegIndex == audioIndex && !t.External), () => "Track selection mismatch.");
                var track = player.State.Tracks.Single(t => t.Type == "sub" && t.Selected && !t.Secondary);
                Console.WriteLine($"  Original subtitles: {track.Language}, {track.Codec}, sid={track.Id}.");
                int reportAt = 0;
                double End() => player.State.Cache.BufferedUntil(player.State.Position, player.State.Duration) ?? 0;
                void Health()
                {
                    probe.Sample();
                    if (player.State.LoadId != load || ui.ErrorButtons.IsVisible || closed.Task.IsCompleted)
                        throw new TestFailure($"Playback interrupted. Relay status {media.LastHttpError}.");
                }
                void Report()
                {
                    var cache = player.State.Cache;
                    Console.WriteLine($"  {watch.Elapsed.TotalSeconds:F1}s at {player.State.Position:F2}s to {End():F3}s; " +
                        $"fw {cache.Bytes / (double)mib:F2}, file {disk.FileBytes / (double)mib:F2}, written {disk.Written}, received {media.Received / (double)mib:F2} MiB. " +
                        $"Native {engine.Snapshot.Cache.Bytes / (double)mib:F2} MiB, PTS {media.DiskClock?.ThroughSeconds:F3} ({media.DiskClock?.ProbeCount} probes, missing {media.DiskClock?.MissingOffset}), gen {disk.Generation}. " +
                        $"Audio {media.AudioBuffer?.ThroughSeconds:F3}, subs {media.BufferedSubtitles.ThroughSeconds:F3}s, " +
                        $"{media.BufferedSubtitles.CueCount} cues; raw {raw.StoredBytes / (double)mib:F2}, overflow {raw.SpilledBytes / (double)mib:F2}, " +
                        $"PCM {media.AudioBuffer?.StoredBytes / (double)mib:F2} MiB, EOF={cache.Eof}.");
                }
                async Task Sample()
                {
                    await Task.Delay(150);
                    Health();
                    if (watch.Elapsed.TotalSeconds >= reportAt)
                    {
                        reportAt += 15;
                        Report();
                    }
                }
                while (player.State.Position < 3 && watch.Elapsed.TotalSeconds < 40) await Sample();
                probe.Phase("baseline");
                double initial = player.State.Position;
                while (player.State.Position < initial + 30 && watch.Elapsed.TotalSeconds < 95) await Sample();
                await engine.SetAsync("pause", "yes");
                await Until(() => player.State.Paused);
                probe.Phase("fill");
                long last = -1;
                var idle = Stopwatch.StartNew();
                while (true)
                {
                    await Sample();
                    var cache = player.State.Cache;
                    if (watch.Elapsed.TotalMinutes > 20 || cache.Eof || disk.Failed || disk.ForwardBytes > limit ||
                        disk.FileBytes > disk.FileLimitBytes || raw.SpilledBytes != 0)
                        throw new TestFailure("Stopped at EOF, transfer or time limit before stable coverage.");
                    if (media.Received != last)
                    {
                        last = media.Received ?? -1;
                        idle.Restart();
                    }
                    bool full = disk.ForwardBytes == limit;
                    if (!full && idle.Elapsed.TotalSeconds > 55) throw new TestFailure("Video prefetch stalled.");
                    if (!full || idle.Elapsed.TotalSeconds < 3) continue;
                    if ((media.DiskClock?.LastEdge == disk.Written && media.AudioBuffer?.ThroughSeconds >= End() - .35 &&
                        media.BufferedSubtitles.ThroughSeconds >= End() - .35) || idle.Elapsed.TotalSeconds > 40) break;
                }
                Report();
                if (media.DiskClock?.LastEdge != disk.Written || media.DiskClock.ThroughSeconds <=
                    (engine.Snapshot.Cache.BufferedUntil(player.State.Position, player.State.Duration) ?? 0))
                    throw new TestFailure("Disk clock did not extend the native playback queue.");
                Console.WriteLine($"  Reached disk edge {media.DiskClock.LastEdge}, file {disk.FileBytes}/{disk.FileLimitBytes} bytes.");
                if (mode == "disk-quick")
                {
                    if (disk.Start <= 0 || disk.FileBytes != disk.FileLimitBytes || disk.ForwardBytes != limit)
                        throw new TestFailure("Did not observe a bounded file after wraparound.");
                    long original = disk.Generation, tail = disk.Written;
                    double oldEnd = End();
                    int target = (int)((player.State.Position + oldEnd) / 2);
                    long network = media.Received ?? 0;
                    await engine.CommandAsync("seek", target.ToString(), "absolute+exact");
                    await Until(() => Math.Abs(player.State.Position - target) < .3 && !player.State.Seeking &&
                        disk.Written > tail && End() >= oldEnd - .35, () => "Cached seek or refill did not complete.");
                    Health();
                    Report();
                    if (disk.Generation != original || disk.FileBytes > disk.FileLimitBytes || disk.Failed ||
                        (media.Received ?? 0) - network > disk.Written - tail + 2 * mib)
                        throw new TestFailure("Cached seek did not reuse contiguous data.");
                    Console.WriteLine($"PASS  Wrapped disk and reused bytes after seek to {target}s. " +
                        $"Added {disk.Written - tail} bytes, received {media.Received - network}.");
                    return;
                }
                if (calls.Sent != 0 || media.BufferedSubtitles.CueCount == 0)
                    throw new TestFailure("Unexpected translation traffic or empty text track.");
                player.Reveal();
                Fire(ui.Subtitle);
                await Task.Delay(250);
                probe.Phase("paused-AI");
                await CheckLargeCoverageAsync(player, ui, engine, calls, track.Id, app.Log, Health);
                int before = calls.Sent;
                long hits = media.AudioBuffer!.Hits;
                await engine.SetAsync("pause", "no");
                await Until(() => !player.State.Paused);
                probe.Phase("play-AI");
                double start = player.State.Position;
                var clock = Stopwatch.StartNew();
                while (clock.Elapsed.TotalSeconds < 30) await Sample();
                Report();
                Console.WriteLine($"  Playback advanced {player.State.Position - start:F2}s. More speech reads {media.AudioBuffer.Hits - hits}, API dispatches {calls.Sent - before}.");
                if (player.State.Position - start < 28) throw new TestFailure("Real-time playback failed.");
            }
            finally
            {
                if (!closed.Task.IsCompleted) player.Close();
                await closed.Task.WaitAsync(Timeout);
            }
        }
        finally { root.Delete(recursive: true); }
    }
}
