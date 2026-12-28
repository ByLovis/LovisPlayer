using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Services;
using LovisPlayer.Playback;

namespace LovisPlayer.UiTests;

internal static partial class Program
{
    private static async Task CaptionChecksAsync()
    {
        await CaptionModelTests.RunAsync();
        await CaptionCacheTests.RunAsync();
        await CaptionTranslationTests.RunAsync();

        var lines = CaptionSession.Clip([new(0, 1, "prior"), new(1, 4, "alpha"), new(12, 16, "beta")], 10, 12, 24);
        if (lines is not [{ Start: 12, End: 14, Text: "alpha" }, { Start: 22, End: 24, Text: "beta" }])
            throw new TestFailure("Caption boundaries.");
        var timeline = new CaptionTimeline();
        for (int i = 0; i <= 100; i++)
        {
            double start = i * CaptionCache.WindowSeconds;
            timeline.Store(i, [new(start, start + 2, "speech")], Math.Max(0, i - 2));
            if (timeline.LineAt(start)?.Text != "speech" || timeline.LineAt(start + 2) != null ||
                (i >= 2 && (!timeline.Has(i - 2) || !timeline.Has(i - 1))) || timeline.LineAt(-.1) != null)
                throw new TestFailure("Long video prefetch or delayed start.");
        }
        if (timeline.Has(0)) throw new TestFailure("Unbounded caption timeline.");
        var track = new PlaybackTrack(2, "audio", "voice", "en", "aac", true, false, 4);
        var session = new CaptionSession(track, _ => { });
        if (!session.Matches(track) || session.Matches(track with { Id = 3 }) ||
            session.Matches(track with { FfmpegIndex = 2 }) || session.Matches(track with { External = true }))
            throw new TestFailure("Caption track identity.");
        var state = new PlaybackSnapshot
        {
            Started = true, Muted = true, Paused = true, Seekable = true, Duration = 60, Tracks = [track]
        };
        if (PlayerWindow.AudioReadRestriction(state, null) != null ||
            PlayerWindow.AudioReadRestriction(state with { Tracks = [track with { External = true }] }, null) == null ||
            PlayerWindow.AudioReadRestriction(state with { Seekable = false }, null) == null ||
            PlayerWindow.AudioReadRestriction(state with { Duration = 0 }, null) == null)
            throw new TestFailure("Recognition requires a readable embedded track and a seekable timeline.");
        Console.WriteLine("PASS  Media clock boundaries, audio track identity and recognition availability.");
    }
}
