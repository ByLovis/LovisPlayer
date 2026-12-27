using System.Text.Json.Serialization;

namespace LovisPlayer.Core;

public sealed class ItemPage
{
    public List<MediaItem> Items { get; init; } = [];
    public int TotalRecordCount { get; init; }
}

public sealed class MediaItem
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string? OriginalTitle { get; init; }
    public string Type { get; init; } = "";
    public string? CollectionType { get; init; }
    public string? SeriesId { get; init; }
    public string? SeasonId { get; init; }
    public string? SeriesName { get; init; }
    public int? IndexNumber { get; init; }
    public int? ParentIndexNumber { get; init; }
    public int? ProductionYear { get; init; }
    public string? OfficialRating { get; init; }
    public double? CommunityRating { get; init; }
    public long? RunTimeTicks { get; init; }
    public bool IsFolder { get; init; }
    public string? Overview { get; init; }
    public string[]? Genres { get; init; }
    public Person[]? People { get; init; }
    public Dictionary<string, string>? ImageTags { get; init; }
    public string[]? BackdropImageTags { get; init; }
    public string? SeriesPrimaryImageTag { get; init; }
    public string? ParentLogoItemId { get; init; }
    public string? ParentLogoImageTag { get; init; }
    public string? ParentBackdropItemId { get; init; }
    public string[]? ParentBackdropImageTags { get; init; }
    public UserProgress? UserData { get; set; }
    public MediaSource[]? MediaSources { get; init; }
    public MediaChapter[]? Chapters { get; init; }
    public MediaTrack[]? MediaStreams { get; init; }
    public int? ChildCount { get; init; }
    public long? Size { get; init; }
    public string? Container { get; init; }
    public string? VideoType { get; init; }

    [JsonIgnore] public bool IsEpisode => Type == "Episode";
    [JsonIgnore] public bool IsSeries => Type == "Series";
    [JsonIgnore] public bool IsVideo => Type is "Movie" or "Episode" or "Video" or "MusicVideo" or "Trailer" or "Recording";
    [JsonIgnore] public double Seconds => Math.Max(0, RunTimeTicks.GetValueOrDefault()) / (double)TimeSpan.TicksPerSecond;
    [JsonIgnore]
    public double Resume => UserData is { Played: false, PlaybackPositionTicks: > 0 } p
        ? p.PlaybackPositionTicks / (double)TimeSpan.TicksPerSecond : 0;
    [JsonIgnore] public double Percent => Seconds > 0 ? Math.Clamp(Resume / Seconds * 100, 0, 100) : 0;
    [JsonIgnore] public string EpisodeNumber => IsEpisode ? $"S{ParentIndexNumber ?? 1:D2}E{IndexNumber ?? 1:D2}" : "";
    [JsonIgnore] public string Title => IsEpisode && !string.IsNullOrEmpty(SeriesName) ? SeriesName : Name;
    [JsonIgnore] public string FullTitle => IsEpisode ? $"{Title}   {EpisodeNumber}  {Name}" : Name;
    [JsonIgnore] public string Year => ProductionYear?.ToString() ?? "";
    [JsonIgnore] public string Rating => CommunityRating is > 0 ? CommunityRating.Value.ToString("0.0") : "";
    [JsonIgnore]
    public string Kind => Type switch
    {
        "Movie" => "电影",
        "Series" => "剧集",
        "Season" => "季",
        "Episode" => "单集",
        "BoxSet" => "合集",
        "Playlist" => "播放列表",
        _ => IsFolder ? "文件夹" : "视频"
    };
    [JsonIgnore]
    public MediaTrack? Video => MediaStreams?.FirstOrDefault(t => t is { Type: "Video", IsExternal: false }) ??
        MediaSources?.FirstOrDefault(s => s != null)?.MediaStreams?.FirstOrDefault(t => t is { Type: "Video", IsExternal: false });
    [JsonIgnore]
    public string Brief => IsEpisode ? $"{EpisodeNumber}  {Name}" :
        Format.Join(Year, Genres?.FirstOrDefault() ?? Kind);
    [JsonIgnore] public string Facts => Format.Join(Kind, Year, Format.Duration(Seconds), Genres == null ? null : string.Join(" / ", Genres.Take(3)));
}

public sealed class Person
{
    public string Name { get; init; } = "";
    public string? Role { get; init; }
    public string? Type { get; init; }
    public string? Id { get; init; }
    public string? PrimaryImageTag { get; init; }
}

public sealed class UserProgress
{
    public long PlaybackPositionTicks { get; set; }
    public bool Played { get; set; }
    public bool IsFavorite { get; set; }
    public int? UnplayedItemCount { get; init; }
}

public sealed class MediaChapter
{
    public int? ChapterIndex { get; init; }
    public string? ImageTag { get; init; }
    public string? Name { get; init; }
    public string? MarkerType { get; init; }
    public long StartPositionTicks { get; init; }
    [JsonIgnore] public double Seconds => StartPositionTicks / (double)TimeSpan.TicksPerSecond;

    // PlaybackInfo and item details can carry different subsets of the selected
    // edition's chapters. Preserve array indices for chapter artwork.
    public static IEnumerable<MediaChapter[]> ForPlayback(MediaItem? media, MediaSource? selected)
    {
        if (selected?.Chapters is { Length: > 0 } playback) yield return playback;
        if (selected?.Id is { Length: > 0 } id &&
            media?.MediaSources?.FirstOrDefault(s => s?.Id == id)?.Chapters is { Length: > 0 } detail &&
            detail != selected.Chapters) yield return detail;
        if (media?.Chapters is { Length: > 0 } common) yield return common;
    }
}

public sealed class PlaybackInfo
{
    public string? PlaySessionId { get; init; }
    public string? ErrorCode { get; init; }
    public MediaSource[] MediaSources { get; init; } = [];
}

public sealed class MediaSource
{
    public string Id { get; init; } = "";
    public string? Container { get; init; }
    public string? Name { get; init; }
    public string? VideoType { get; init; }
    public string? IsoType { get; init; }
    public long? Size { get; init; }
    public int? Bitrate { get; init; }
    public int? DefaultAudioStreamIndex { get; init; }
    public int? DefaultSubtitleStreamIndex { get; init; }
    public long? RunTimeTicks { get; init; }
    public bool? SupportsDirectPlay { get; init; }
    public bool? SupportsDirectStream { get; init; }
    public bool? SupportsTranscoding { get; init; }
    public string? DirectStreamUrl { get; init; }
    public string? TranscodingUrl { get; init; }
    public MediaTrack[]? MediaStreams { get; init; }
    public MediaChapter[]? Chapters { get; init; }
    [JsonIgnore]
    public string Label => MediaVersions.Label(this, 0);
}

public sealed class MediaTrack
{
    public string Type { get; init; } = "";
    public int Index { get; init; }
    public string? Language { get; init; }
    public string? DisplayTitle { get; init; }
    public string? Codec { get; init; }
    public string? Profile { get; init; }
    public string? ChannelLayout { get; init; }
    public int? Channels { get; init; }
    public string? ColorTransfer { get; init; }
    public string? VideoRange { get; init; }
    public string? ExtendedVideoType { get; init; }
    public string? DeliveryUrl { get; init; }
    public string? DeliveryMethod { get; init; }
    public bool IsExternal { get; init; }
    public bool IsDefault { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public int? BitDepth { get; init; }
    public int? Bitrate { get; init; }
    [JsonIgnore]
    public string Resolution => Width switch
    {
        >= 7200 => "8K",
        >= 3600 => "4K",
        >= 2400 => "2K",
        >= 1800 => "1080P",
        >= 1200 => "720P",
        _ => Height is > 0 ? $"{Height}P" : ""
    };
    private static string? NamedHdr(string? format) => format?.Trim().ToLowerInvariant() switch
    {
        "dolbyvision" or "dolby vision" or "dovi" or "dv" => "Dolby Vision",
        "hdr10plus" or "hdr10+" => "HDR10+",
        "hdr10" => "HDR10",
        "hyperloggamma" or "hlg" => "HLG",
        _ => null
    };
    [JsonIgnore]
    public string Hdr => NamedHdr(ExtendedVideoType) ?? NamedHdr(VideoRange) ?? (ColorTransfer?.ToLowerInvariant() switch
    {
        "arib-std-b67" or "aribstdb67" or "hlg" => "HLG",
        "smpte2084" or "smpte-st-2084" or "pq" => "HDR",
        _ when HasRange("HDR") => "HDR",
        _ => ""
    });
    [JsonIgnore]
    public string DynamicRange => Hdr is { Length: > 0 } hdr ? hdr : HasRange("SDR") ? "SDR" : "";
    private bool HasRange(string range) => string.Equals(VideoRange?.Trim(), range, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(ExtendedVideoType?.Trim(), range, StringComparison.OrdinalIgnoreCase);
}

public static class Format
{
    public static string Time(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0 || seconds > TimeSpan.MaxValue.TotalSeconds - 1) return "00:00";
        var s = (long)seconds;
        return s >= 3600 ? $"{s / 3600}:{s % 3600 / 60:00}:{s % 60:00}" : $"{s / 60:00}:{s % 60:00}";
    }

    public static string Duration(double seconds) => seconds switch
    {
        <= 0 => "",
        < 60 => $"{(int)seconds} 秒",
        < 3600 => $"{(int)seconds / 60} 分钟",
        _ => $"{(int)seconds / 3600} 小时 {(int)seconds % 3600 / 60} 分钟"
    };

    public static string Size(long size) => size switch
    {
        >= 1L << 30 => $"{size / (double)(1L << 30):0.##} GB",
        >= 1L << 20 => $"{size / (double)(1L << 20):0.#} MB",
        >= 1L << 10 => $"{size / 1024d:0.#} KB",
        _ => $"{size} B"
    };

    public static string Join(params string?[] parts) => string.Join("  ·  ", parts.Where(s => !string.IsNullOrWhiteSpace(s)));
}
