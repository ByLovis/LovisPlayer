using System.Text.Json;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Services;
using LovisPlayer.Playback;

namespace LovisPlayer.UiTests;

internal static partial class Program
{
    private static async Task AudioPrereadAsync(string? modelPath)
    {
        var source = JsonSerializer.Deserialize<LibrarySource>(Console.ReadLine() ?? "");
        if (source is not { Kind: SourceKind.Emby, Secret.Length: > 0, DeviceId.Length: > 0 } ||
            !Uri.TryCreate(source.Address, UriKind.Absolute, out var origin) || origin.Scheme != "https")
            throw new TestFailure("Expected an authorized HTTPS Emby source.");
        var root = Directory.CreateTempSubdirectory("LovisPlayer-audio-");
        try
        {
            using var app = new PlayerServices(root.FullName);
            app.Settings.DeviceId = source.DeviceId;
            app.Settings.ReportProgress = app.Settings.KeepHistory = false;
            app.Settings.Player = new() { Mute = true, Volume = 0 };
            using var recognizer = modelPath == null ? null : new CaptionRecognizer(
                CaptionModels.All.Single(m => m.Id == "tiny"), modelPath, "en", preferGpu: false);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var ct = timeout.Token;
            int checkedFiles = 0;
            while (Console.ReadLine() is { Length: > 0 } id)
            {
                checkedFiles++;
                var item = new PlayItem("Media", id, source) { IsTest = true, Restart = true };
                await using var media = new MediaSession(app, item);
                await media.PrepareAsync(ct);
                await using var player = new MpvPlayer(0, app.Settings.Player);
                await player.LoadAsync(media.Address, 0, media.InitialTracks, ct);
                await Until(() => player.Snapshot is { Started: true, Seeking: false } && player.Snapshot.Position > .2);
                await player.SetAsync("pause", "yes");
                var state = player.Snapshot;
                var track = state.Tracks.Single(t => t.Type == "audio" && t.Selected);
                Console.WriteLine($"Duration={state.Duration:F3}, seek={state.Seekable}, direct={media.Ticket?.Transcoding == false}, " +
                    $"length={media.Buffer?.Length}, disk={media.Buffer?.DiskActive}, codec={track.Codec}, external={track.External}, " +
                    $"index={track.FfmpegIndex}, chapters={state.Chapters.Count}, editions={state.Editions.Count}, " +
                    $"selected={state.Editions.FirstOrDefault(e => e.Selected)?.Id}, demux={await player.GetAsync("file-format")}, " +
                    $"active={await player.GetAsync("current-edition")}, demuxer={await player.GetAsync("current-demuxer")}.");
                if (!state.CanReadTimeline || PlayerWindow.AudioReadRestriction(state, media) != null ||
                    media.Buffer?.Disk is not { Available: true } disk || disk.CapacityBytes != 1024L * 1024 * 1024)
                    throw new TestFailure("Playback refused a seekable internal track.");
                async Task CheckAsync(int at)
                {
                    long restarts = player.Snapshot.RestartCount;
                    await player.CommandAsync("seek", at.ToString(), "absolute+exact");
                    await Until(() => player.Snapshot is { Started: true, Seeking: false } current &&
                        current.RestartCount > restarts && Math.Abs(current.Position - at) < .4);
                    var s = player.Snapshot;
                    int? edition = s.TimelineEdition;
                    if (PlayerWindow.AudioReadRestriction(s, media) != null)
                        throw new TestFailure("Pre-reading disabled after a seek.");
                    var audio = s.Tracks.Single(t => t.Type == "audio" && t.Selected);
                    var prepared = media.AudioBuffer ?? throw new TestFailure("No audio store.");
                    await Until(() =>
                    {
                        var raw = player.Snapshot;
                        media.UpdateDiskClock(raw);
                        var sample = media.WithDiskCache(raw);
                        prepared.Update(sample);
                        return sample.Cache.Seconds > 18 && prepared.Covers(audio, at + 5, 12, edition);
                    }, () => $"No audio ahead at edition {edition}, through={prepared.ThroughSeconds:F3}, " +
                        $"clock={media.DiskClock?.ThroughSeconds:F3}, native={player.Snapshot.Cache.Seconds:F3}.");
                    long hits = prepared.Hits;
                    var pcm = await media.ReadAudioWindowAsync(audio, at + 5, 12, ct, s.Duration, edition);
                    if (pcm.Length != 12 * CaptionAudio.SampleRate || prepared.Hits <= hits ||
                        edition != null && prepared.Covers(audio, at + 5, 12, edition == 0 ? 1 : 0))
                        throw new TestFailure("PCM length, edition isolation or read-ahead reuse failed.");
                    var lines = recognizer == null ? null : await recognizer.DecodeAsync(pcm, ct);
                    var subtitle = s.Tracks.FirstOrDefault(t => t.Type == "sub" && !t.External && SubtitleCue.IsText(t.Codec));
                    if (subtitle != null)
                    {
                        var window = await SubtitleReader.ReadBufferedWindowAsync(media.Buffer!, subtitle.Id,
                            at + 5, 8, ct, subtitle.FfmpegIndex, edition, s.Duration);
                        Console.WriteLine($"  Subtitle through={window.ThroughSeconds:F3}s, cues={window.Cues.Length}.");
                        if (window.ThroughSeconds < at + 12.8) throw new TestFailure("Subtitle window incomplete.");
                    }
                    Console.WriteLine($"PASS  edition={edition?.ToString() ?? "single"}, seek={at}s, audio through={prepared.ThroughSeconds:F3}s, " +
                        $"clock={media.DiskClock?.ThroughSeconds:F3}s, reused={pcm.Length} samples, recognized={lines?.Length}.");
                }

                await CheckAsync(825);
                foreach (var other in state.Editions.Where(e => !e.Selected))
                {
                    await player.SelectEditionAsync(other.Id);
                    await Until(() => player.Snapshot.Started && player.Snapshot.TimelineEdition == other.Id);
                    await player.SetAsync("pause", "yes");
                    await CheckAsync(825);
                }
            }
            if (checkedFiles == 0) throw new TestFailure("Expected at least one Emby movie.");
        }
        finally { root.Delete(recursive: true); }
    }
}
