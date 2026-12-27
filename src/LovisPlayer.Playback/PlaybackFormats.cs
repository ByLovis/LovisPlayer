using LovisPlayer.Core;

namespace LovisPlayer.Playback;

/// <summary>Formats of the selected input tracks. These describe neither the display nor the receiver.</summary>
public readonly record struct PlaybackFormats(string? Video, string? Audio)
{
    public static PlaybackFormats Identify(PlaybackSnapshot state, PlaybackTicket? ticket = null)
    {
        if (!state.Loaded || !state.Started) return default;
        var picture = state.Tracks.FirstOrDefault(t => t is { Type: "video", Selected: true, AlbumArt: false });
        var sound = state.Tracks.FirstOrDefault(t => t is { Type: "audio", Selected: true });
        return new(picture == null ? null : VideoFormat(picture, state.Diagnostics, ticket),
            sound == null ? null : AudioFormat(sound, ticket));
    }

    private static string? VideoFormat(PlaybackTrack track, PlaybackDiagnostics signal, PlaybackTicket? ticket)
    {
        if (track.DolbyVisionProfile > 0 || signal.InputMatrix == "dolbyvision" ||
            MatchingStream(track, ticket)?.Hdr == "Dolby Vision") return "Dolby Vision";
        return signal.InputTransfer switch
        {
            "pq" => "HDR",
            "hlg" => "HDR · HLG",
            _ => null
        };
    }

    private static string? AudioFormat(PlaybackTrack track, PlaybackTicket? ticket)
    {
        string profile = (string.IsNullOrWhiteSpace(track.Profile)
            ? MatchingStream(track, ticket)?.Profile ?? "" : track.Profile).Trim().ToUpperInvariant();
        return track.Codec.ToLowerInvariant() switch
        {
            "truehd" or "eac3" when profile is "ATMOS" or "DOLBY ATMOS" => "Dolby Atmos",
            "truehd" when profile is "DOLBY TRUEHD + DOLBY ATMOS" => "Dolby Atmos",
            "eac3" when profile is "DOLBY DIGITAL PLUS + DOLBY ATMOS" => "Dolby Atmos",
            "truehd" => "Dolby TrueHD",
            "ac3" => "Dolby Digital",
            "eac3" => "Dolby Digital Plus",
            "ac4" => "Dolby AC-4",
            "dts" or "dca" or "dts-hd" => profile switch
            {
                "DTS-HD MA + DTS:X" or "DTS-HD MA + DTS:X IMAX" or "DTS:X" => "DTS:X",
                "DTS-HD MA" => "DTS-HD MA",
                "DTS-HD HRA" => "DTS-HD HRA",
                _ => "DTS"
            },
            _ => null
        };
    }

    // Profiles can be absent on hardware paths or passthrough. Never consult an unselected version,
    // a transcoded source's original streams, a filename, or a free-text track title.
    private static MediaTrack? MatchingStream(PlaybackTrack track, PlaybackTicket? ticket)
    {
        if (ticket is not { Transcoding: false, Source.MediaStreams: { } streams } ||
            track.External || track.FfmpegIndex is null or < 0 || string.IsNullOrWhiteSpace(track.Codec)) return null;
        MediaTrack? match = null;
        foreach (var candidate in streams)
        {
            if (candidate is not { IsExternal: false } || candidate.Index != track.FfmpegIndex ||
                !string.Equals(candidate.Type, track.Type, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(candidate.Codec, track.Codec, StringComparison.OrdinalIgnoreCase)) continue;
            if (match != null) return null;
            match = candidate;
        }
        return match;
    }
}
