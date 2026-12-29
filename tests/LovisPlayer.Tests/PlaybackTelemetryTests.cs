using LovisPlayer.Core;
using LovisPlayer.Playback;

namespace LovisPlayer.Tests;

internal static class PlaybackTelemetryTests
{
    public static void Run()
    {
        var queue = new PlaybackCache(6, 17, 8192, 4096, false);
        Check(queue.BufferedUntil(10, 60) == 17, "use cache-end, not a time derived from bytes or reader-pts");
        Check((queue with { End = null }).BufferedUntil(10, 60) == 16, "duration-only cache");
        Check((queue with { End = 90_000 }).BufferedUntil(10, 60) == 16, "segmented stream timestamps");
        Check((queue with { End = 59.9, Eof = true }).BufferedUntil(55, 60) == 60, "codec reordering at EOF");
        Check((queue with { Eof = true }).BufferedUntil(10, 60) == 17, "truncated connection");
        Check(queue.BufferedUntil(45, 60) == null, "discard the old queue after seeking past its endpoint");
        Check(queue.BufferedUntil(10, 0) == null && default(PlaybackCache).BufferedUntil(10, 60) == null,
            "live and empty cache must not invent a percentage");
        var ranges = default(PlaybackCache) with { SeekableRanges = [(4, 20), (45, 60)] };
        Check(ranges.BufferedUntil(10, 60) == 20 && ranges.BufferedUntil(35, 60) == null &&
            ranges.BufferedUntil(46, 60) == 60, "only the range containing the playhead can fill a missing cache timestamp");

        var video = new PlaybackTrack(1, "video", "Dolby Vision", "", "hevc", true, false, 0);
        var audio = new PlaybackTrack(1, "audio", "Dolby Atmos", "", "aac", true, false, 1);
        var alternate = new PlaybackTrack(2, "audio", "", "", "dts", false, false, 2);
        var state = new PlaybackSnapshot
        {
            Loaded = true,
            Started = true,
            Tracks = [video, audio, alternate],
            Diagnostics = new() { InputTransfer = "bt.1886", OutputColor = "PQ (HDR)", Display = new() { HdrEnabled = true } }
        };
        Check(PlaybackFormats.Identify(state) == default, "ignore output, titles and unselected tracks");
        var hdr = state with { Diagnostics = new() { InputTransfer = "pq", OutputColor = "sRGB" } };
        Check(PlaybackFormats.Identify(hdr with { Started = false }) == default, "wait for playback restart");
        Check(PlaybackFormats.Identify(hdr with { Loaded = false }) == default, "ignore stale state");
        Check(PlaybackFormats.Identify(hdr).Video == "HDR", "PQ on an SDR desktop");
        Check(PlaybackFormats.Identify(hdr with { Tracks = [video with { AlbumArt = true }] }) == default, "cover art");
        Check(PlaybackFormats.Identify(hdr with { Diagnostics = new() { InputTransfer = "hlg" } }).Video == "HDR · HLG", "HLG");
        Check(PlaybackFormats.Identify(hdr with { Tracks = [video with { DolbyVisionProfile = 8 }] }).Video == "Dolby Vision",
            "Dolby Vision profile overrides base layer");
        Check(PlaybackFormats.Identify(hdr with { Tracks = [video with { DolbyVisionProfile = 8, Selected = false }] }) == default,
            "an unselected Dolby Vision track must not trigger a badge");
        Check(PlaybackFormats.Identify(hdr with { Tracks = [video with { DolbyVisionProfile = 0 }] }).Video == "HDR",
            "absent Dolby Vision configuration falls back to the decoded HDR signal");
        Check(PlaybackFormats.Identify(hdr with { Diagnostics = new() { InputMatrix = "dolbyvision" } }).Video == "Dolby Vision",
            "Dolby Vision matrix");

        string? Audio(string codec, string profile = "") => PlaybackFormats.Identify(state with
        {
            Tracks = [audio with { Codec = codec, Profile = profile }]
        }).Audio;
        Check(Audio("ac3") == "Dolby Digital" && Audio("eac3") == "Dolby Digital Plus", "Dolby Digital formats");
        Check(Audio("truehd") == "Dolby TrueHD" && Audio("eac3", "not Atmos") == "Dolby Digital Plus",
            "no Atmos without a recognized profile");
        Check(Audio("eac3", "Dolby Digital Plus") == "Dolby Digital Plus" &&
            Audio("eac3", "Dolby TrueHD + Dolby Atmos") == "Dolby Digital Plus" &&
            Audio("ac3", "Dolby Atmos") == "Dolby Digital" && Audio("aac", "Dolby Atmos") == null,
            "a misleading or mismatched profile must not promote the selected codec to Atmos");
        Check(Audio("truehd", "Dolby TrueHD + Dolby Atmos") == "Dolby Atmos" &&
            Audio("eac3", "Dolby Digital Plus + Dolby Atmos") == "Dolby Atmos", "Atmos profiles");
        Check(Audio("dca") == "DTS" && Audio("dts", "DTS-HD MA") == "DTS-HD MA" &&
            Audio("dts", "DTS-HD MA + DTS:X IMAX") == "DTS:X", "DTS profiles");

        var ticket = new PlaybackTicket("movie", new MediaSource
        {
            MediaStreams =
            [
                new() { Type = "Video", Index = 0, Codec = "hevc", ExtendedVideoType = "DolbyVision" },
                new() { Type = "Audio", Index = 1, Codec = "EAC3", Profile = "Dolby Atmos" }
            ]
        }, "local", new(new Uri("https://fixture.invalid/movie")), [], false);
        var direct = hdr with { Tracks = [video, audio with { Codec = "eac3" }] };
        Check(PlaybackFormats.Identify(direct, ticket) == new PlaybackFormats("Dolby Vision", "Dolby Atmos"),
            "matched direct stream metadata");
        Check(PlaybackFormats.Identify(direct, ticket with { Transcoding = true }) == new PlaybackFormats("HDR", "Dolby Digital Plus"),
            "ignore original tracks after transcoding");
        foreach (var plain in new[] { audio with { Profile = "Dolby Digital Plus" }, audio with { FfmpegIndex = 2 },
                     audio with { External = true }, audio with { FfmpegIndex = null } })
            Check(PlaybackFormats.Identify(direct with { Tracks = [plain with { Codec = "eac3" }] }, ticket).Audio == "Dolby Digital Plus",
                "server Atmos metadata must correspond to the selected track and not override its profile");
        var ambiguous = ticket with
        {
            Source = new MediaSource
            {
                MediaStreams = [.. ticket.Source.MediaStreams!, new() { Index = 0, Type = "Video", Codec = "hevc" }]
            }
        };
        Check(PlaybackFormats.Identify(hdr, ambiguous).Video == "HDR", "conflicting stream indices");
        foreach (var mismatch in new[] { video with { Codec = "h264" }, video with { External = true },
                     video with { FfmpegIndex = null }, video with { FfmpegIndex = 3 } })
            Check(PlaybackFormats.Identify(hdr with { Tracks = [mismatch] }, ticket).Video == "HDR", "unmatched original stream");

        string pcm = PlaybackDiagnostics.DescribeAudioOutput("wasapi", "floatp", "stereo", 48000);
        Check(pcm.Contains("PCM") && pcm.Contains("48000 Hz") && !pcm.Contains("直通"), "decoded PCM output");
        string bitstream = PlaybackDiagnostics.DescribeAudioOutput("wasapi", "spdif-eac3", "stereo", 192000);
        Check(bitstream.Contains("码流直通") && bitstream.Contains("E-AC-3") && !bitstream.Contains("stereo") &&
            !bitstream.Contains("Atmos"), "passthrough has a carrier format but no receiver capability claim");
        Check(PlaybackDiagnostics.DescribeAudioOutput("null", "spdif-truehd", "", 0) == "无音频设备", "no physical audio sink");
        Console.WriteLine("PASS  Playback cache endpoints and selected HDR, Dolby and DTS input formats.");
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException("Playback telemetry: " + message);
    }
}
