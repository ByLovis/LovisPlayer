using System.Diagnostics;
using System.Text.Json;
using LovisPlayer.Core;
using LovisPlayer.Desktop.Services;
using LovisPlayer.Playback;

namespace LovisPlayer.UiTests;

internal static partial class Program
{
    private static async Task SeekPrereadAsync(string? modelPath)
    {
        var source = JsonSerializer.Deserialize<LibrarySource>(Console.ReadLine() ?? "");
        if (source is not { Kind: SourceKind.Emby, Secret.Length: > 0, DeviceId.Length: > 0 } ||
            !Uri.TryCreate(source.Address, UriKind.Absolute, out var address) || address.Scheme != "https")
            throw new TestFailure("Expected an authorized HTTPS Emby profile.");
        var root = Directory.CreateTempSubdirectory("LovisPlayer-seek-");
        try
        {
            if (modelPath != null && !SubtitleTranslationOptions.HasOpenAiKey)
                throw new TestFailure("The opt-in translation check requires OPENAI_API_KEY.");
            var calls = new LiveCalls(36);
            using var app = new PlayerServices(root.FullName, translationHttp: new(calls));
            app.Settings.DeviceId = source.DeviceId;
            app.Settings.KeepHistory = app.Settings.ReportProgress = false;
            app.Settings.Player = new() { Mute = true, Volume = 0, DiskCache = true, BufferMb = 1024 };
            using var recognizer = modelPath == null ? null : new CaptionRecognizer(
                CaptionModels.All.Single(m => m.Id == "tiny"), modelPath, "en", preferGpu: false);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            var ct = timeout.Token;
            int checkedFiles = 0;
            while (Console.ReadLine() is { Length: > 0 } id)
            {
                var entry = new PlayItem("Media", id, source) { IsTest = true, Restart = true };
                await using var media = new MediaSession(app, entry);
                await media.PrepareAsync(ct);
                await using var player = new MpvPlayer(0, app.Settings.Player);
                await player.LoadAsync(media.Address, 0, media.InitialTracks, ct);
                await Until(() => player.Snapshot.Started && player.Snapshot.Position > .25);
                var initial = player.Snapshot;
                var audio = initial.Tracks.Single(t => t.Type == "audio" && t.Selected);
                if (!initial.Seekable || initial.Duration < 3200 || media.Buffer?.Disk is not { Available: true } disk ||
                    media.AudioBuffer is not { } prepared || media.DiskClock is not { } clock)
                    throw new TestFailure("Expected a long, seekable video with an active disk cache.");
                Console.WriteLine($"duration={initial.Duration:F1}, bytes={disk.Length}, edition={initial.TimelineEdition}, codec={audio.Codec}");
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                int recognized = 0, translated = 0;
                bool translationFailed = false;
                var session = new CaptionSession(audio, text => { if (text.Contains("已识别")) recognized++; },
                    app.Log, initial.LoadId, initial.TimelineEdition);
                using var translation = new CaptionTranslation(app.Translator, new()
                {
                    Endpoint = SubtitleTranslationOptions.OpenAiBase, TargetLanguage = "zh-CN", IncludeContext = false
                }, "zh-CN", (text, error) =>
                {
                    if (error) translationFailed = true;
                    else if (text.Contains("已翻译")) translated++;
                }, stop.Token);
                var speech = recognizer == null ? null : session.RunAsync(media.Address, recognizer, null, stop.Token, media);
                PlaybackSnapshot Tick()
                {
                    var raw = player.Snapshot;
                    media.UpdateDiskClock(raw);
                    var state = media.WithDiskCache(raw);
                    media.PrepareTracks(state, null);
                    if (speech != null) session.Update(state, state.Seeking, 0, translation);
                    return state;
                }
                try
                {
                    await Until(() => Tick().Cache.Seconds > 10);
                    double[] targets = [887.16, 1543.06, 1914.61, 3131.62, 1561.11, 825.0];
                    foreach (double at in targets)
                    {
                        int before = recognized;
                        long restarts = player.Snapshot.RestartCount;
                        await player.CommandAsync("seek", at.ToString(System.Globalization.CultureInfo.InvariantCulture), "absolute+exact");
                        await Until(() => Tick() is { Started: true, Seeking: false } s &&
                            s.RestartCount > restarts && Math.Abs(s.Position - at) < 2);
                        var wait = Stopwatch.StartNew();
                        bool ready = false;
                        while (wait.Elapsed.TotalSeconds < 18)
                        {
                            var state = Tick();
                            if (speech is { IsCompleted: true }) await speech;
                            if (translationFailed) throw new TestFailure("Speech translation failed after a seek.");
                            ready = clock.ThroughSeconds >= state.Position + 12 && prepared.ThroughSeconds >= state.Position + 6 &&
                                (speech == null || recognized > before && (at != targets[^1] || translated > 0));
                            if (ready) break;
                            await Task.Delay(80, ct);
                        }
                        var sample = Tick();
                        Console.WriteLine($"seek={at}, pos={sample.Position:F2}, native={player.Snapshot.Cache.Seconds:F2}, " +
                            $"disk={disk.Generation}:{disk.Start}-{disk.Consumed}-{disk.Written}, clock={clock.ThroughSeconds:F2}, " +
                            $"probes={clock.ProbeCount}, gap={clock.MissingOffset}, pcm={prepared.ThroughSeconds:F2}, " +
                            $"recognized={recognized}, translated={translated}, elapsed={wait.ElapsedMilliseconds}ms.");
                        if (!ready) throw new TestFailure("Disk clock, audio or captions stalled after a seek.");
                    }
                    checkedFiles++;
                }
                finally
                {
                    stop.Cancel();
                    if (speech != null)
                        try { await speech; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                }
            }
            if (checkedFiles == 0) throw new TestFailure("Expected at least one Emby movie ID.");
        }
        finally { root.Delete(recursive: true); }
    }
}
