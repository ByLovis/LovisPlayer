namespace LovisPlayer.Core;

public enum MediaVersionPreference { ServerOrder, HighestBitrate, LowestBitrate }

/// <summary>Display facts for a single file. A missing field is not a negative HDR result.</summary>
public sealed record MediaVersionInfo(MediaTrack? Video, string Bitrate, string Name, string Container, string Size)
{
    public string Resolution => Video?.Resolution ?? "";
    public string Range => Video?.DynamicRange ?? "";
    public string Quality => Format.Join(Resolution, Bitrate, Range);
    public string Label => Format.Join(Quality, Name, Container, Size) is { Length: > 0 } text ? text : "画质未知";
}

/// <summary>Ranks the encodes of a single Emby item. This is not a streaming bandwidth cap.</summary>
public static class MediaVersions
{
    public static MediaSource? Preferred(IEnumerable<MediaSource?> sources, MediaVersionPreference preference,
        double duration, bool negotiated = false)
    {
        if (preference is not (MediaVersionPreference.HighestBitrate or MediaVersionPreference.LowestBitrate))
            return null;

        MediaSource? selected = null;
        double best = 0;
        foreach (var candidate in sources)
        {
            if (candidate == null || string.IsNullOrWhiteSpace(candidate.Id)) continue;
            if (!Usable(candidate, negotiated)) continue;
            double rate = BitsPerSecond(candidate, duration);
            if (rate <= 0) continue;
            if (selected != null && (preference == MediaVersionPreference.HighestBitrate ? rate <= best : rate >= best))
                continue;
            best = rate;
            selected = candidate;
        }
        return selected;
    }

    internal static bool Usable(MediaSource? source, bool negotiated)
    {
        if (source == null) return false;
        if (source is { SupportsDirectPlay: false, SupportsDirectStream: false })
            return !string.IsNullOrWhiteSpace(source.TranscodingUrl) || (!negotiated && source.SupportsTranscoding != false);
        // A remote disc image needs a server-side transcode. Passing the raw
        // ISO stream to the network player is unsupported.
        return !string.Equals(source.Container, "iso", StringComparison.OrdinalIgnoreCase);
    }

    // Server bitrate is the complete file rate. When absent, calculate an average
    // from that version's bytes and duration. A lone video stream is a last resort.
    private static double BitsPerSecond(MediaSource? source, double duration, MediaItem? fallback = null)
    {
        if (source?.Bitrate is > 0) return source.Bitrate.Value;
        if (source?.RunTimeTicks is > 0) duration = source.RunTimeTicks.Value / (double)TimeSpan.TicksPerSecond;
        long? size = source?.Size is > 0 ? source.Size : fallback?.Size;
        if (size is > 0 && duration > 0) return size.Value * 8d / duration;
        return source?.MediaStreams?.FirstOrDefault(track =>
            track is { Type: "Video", IsExternal: false, Bitrate: > 0 })?.Bitrate ?? fallback?.Video?.Bitrate ?? 0;
    }

    public static string Label(MediaSource source, double duration) => Describe(source, duration, null).Label;

    public static MediaVersionInfo Describe(MediaItem item, MediaSource? version = null)
    {
        // Only the first source can inherit the item's video, size or container.
        // Check the unfiltered server order before dropping unusable picker entries.
        var first = item.MediaSources?.FirstOrDefault(s => s != null);
        var source = version ?? first;
        return Describe(source, item.Seconds, source == first ? item : null);
    }

    private static MediaVersionInfo Describe(MediaSource? source, double duration, MediaItem? fallback)
    {
        var video = source?.MediaStreams?.FirstOrDefault(t => t is { Type: "Video", IsExternal: false }) ?? fallback?.Video;
        double bitrate = BitsPerSecond(source, duration, fallback);
        string rate = "";
        if (bitrate > 0)
        {
            string amount = bitrate >= 1_000_000 ? $"{bitrate / 1_000_000:0.##} Mbps" : $"{bitrate / 1000:0.#} kbps";
            rate = source?.Bitrate is > 0 ? amount : $"约 {amount}";
        }
        string name = source?.Name?.ReplaceLineEndings(" ").Trim() ?? "";
        string container = (source?.Container ?? fallback?.Container)?.Split(',')[0].Trim().ToUpperInvariant() ?? "";
        if (name.Contains("://", StringComparison.Ordinal) || name.Equals(container, StringComparison.OrdinalIgnoreCase))
            name = "";
        long? bytes = source?.Size is > 0 ? source.Size : fallback?.Size;
        return new(video, rate, name, container, bytes is > 0 ? Format.Size(bytes.Value) : "");
    }
}
