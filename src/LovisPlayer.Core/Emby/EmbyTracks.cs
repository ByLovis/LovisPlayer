namespace LovisPlayer.Core;

/// <summary>Indices belong to one Emby media source. A null choice leaves that lane on automatic.</summary>
public readonly record struct StreamSelection(int? AudioIndex = null, int? SubtitleIndex = null)
{
    // Local presentation only. PlaybackInfo and progress reports use the original stream index.
    public bool TranslateSubtitle { get; init; }
    public const int SubtitlesOff = -1;
    public bool RequiresSource => AudioIndex >= 0 || SubtitleIndex >= 0;
}

public static class EmbyTracks
{
    // PlaybackInfo can omit metadata present on the detail page. Item-level
    // streams describe the first file only, even when a second file reuses IDs.
    public static MediaTrack[] For(MediaItem item, MediaSource? source, string type)
    {
        var first = item.MediaSources?.FirstOrDefault(s => s != null);
        var detail = source == null ? first : item.MediaSources?.FirstOrDefault(s => s != null &&
            (s == source || !string.IsNullOrEmpty(source.Id) && s.Id == source.Id));
        bool Matches(MediaTrack? track) => track != null && track.Type == type && track.Index >= 0;
        var tracks = source?.MediaStreams;
        if (tracks?.Any(Matches) != true) tracks = detail?.MediaStreams;
        if (tracks?.Any(Matches) != true && detail == first) tracks = item.MediaStreams;
        return (tracks ?? []).Where(Matches).DistinctBy(t => t.Index).ToArray();
    }

    public static bool Selectable(MediaTrack track) => track.Type switch
    {
        "Audio" => !track.IsExternal || !string.IsNullOrWhiteSpace(track.DeliveryUrl),
        "Subtitle" => !track.IsExternal || SubtitleExtension(track) != null,
        _ => false
    };

    internal static string? SubtitleExtension(MediaTrack track) => track.Codec?.ToLowerInvariant() switch
    {
        "ass" or "ssa" => "ass",
        "webvtt" or "vtt" => "vtt",
        "srt" or "subrip" => "srt",
        _ => null
    };
}
