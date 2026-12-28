namespace LovisPlayer.Desktop.Services;

/// <summary>Only describe tracks and size reported by the server for the selected file.</summary>
internal sealed record MediaFileFacts(string Resolution, string Range, string Codec, string Depth,
    string Audio, string Container, string Size)
{
    public static MediaFileFacts From(MediaItem item, MediaSource? version = null, int? audioIndex = null)
    {
        var first = item.MediaSources?.FirstOrDefault(s => s != null);
        var source = version ?? first;
        // Item-level fields normally describe only the first version. Don't mix two encodes.
        bool useItem = source == first;
        var tracks = source?.MediaStreams;
        var fallback = useItem ? item.MediaStreams : null;
        var info = MediaVersions.Describe(item, source);
        var video = info.Video;
        MediaTrack? AudioTrack(MediaTrack[]? streams)
        {
            if (streams == null) return null;
            var audio = streams.Where(t => t is { Type: "Audio", IsExternal: false });
            return audio.FirstOrDefault(t => t.Index == source?.DefaultAudioStreamIndex) ??
                audio.FirstOrDefault(t => t.IsDefault) ?? audio.FirstOrDefault();
        }
        var selected = audioIndex.HasValue
            ? EmbyTracks.For(item, source, "Audio").FirstOrDefault(t => t.Index == audioIndex) : null;
        var audio = selected ?? AudioTrack(tracks) ?? AudioTrack(fallback);
        return new(info.Resolution, info.Range, Code(video), video?.BitDepth is > 0 ? $"{video.BitDepth} bit" : "",
            $"{Code(audio)} {Layout(audio)}".Trim(), info.Container, info.Size);
    }

    internal static string Language(MediaTrack track) => track.Language?.Trim().ToLowerInvariant() switch
    {
        "zh" or "zho" or "chi" or "cmn" => "中文",
        "zh-hans" or "zh-cn" or "chs" => "简体中文",
        "zh-hant" or "zh-tw" or "cht" => "繁体中文",
        "yue" or "zh-hk" => "粤语",
        "en" or "eng" => "英语",
        "ja" or "jpn" => "日语",
        "ko" or "kor" => "韩语",
        "fr" or "fra" or "fre" => "法语",
        "de" or "deu" or "ger" => "德语",
        "es" or "spa" => "西班牙语",
        "it" or "ita" => "意大利语",
        "ru" or "rus" => "俄语",
        null or "und" => "",
        var value => value.ToUpperInvariant()
    };
    private static string Title(MediaTrack track)
    {
        string title = track.DisplayTitle?.ReplaceLineEndings(" ").Trim() ?? "";
        return title.Contains("://", StringComparison.Ordinal) ? "" : title;
    }

    public static string TrackLabel(MediaTrack track, int? defaultIndex)
    {
        string title = Title(track);
        string code = Code(track);
        string layout = Layout(track);
        string? Extra(string value) => title.Contains(value, StringComparison.OrdinalIgnoreCase) ? null : value;
        string label = Format.Join(title, Extra(Language(track)), $"{Extra(code)} {Extra(layout)}".Trim());
        if (label.Length == 0) label = $"{(track.Type == "Audio" ? "音轨" : "字幕")} {track.Index}";
        return Format.Join(label, track.IsExternal ? Extra("外挂") : track.Type == "Subtitle" ? Extra("内封") : null,
            (defaultIndex.HasValue ? defaultIndex == track.Index : track.IsDefault) ? Extra("默认") : null);
    }

    public static IEnumerable<string> TrackSummaries(MediaTrack[] tracks, int index)
    {
        var track = tracks[index];
        string language = Language(track);
        string title = Title(track);
        string name = title.Length is > 0 and <= 8 ? title : language;
        if (name.Length == 0) name = Code(track);
        string shortName = name switch
        {
            "简体中文" => "简中",
            "繁体中文" => "繁中",
            _ => name
        };
        bool same = tracks.Any(other => other != track && other.IsExternal == track.IsExternal &&
            Language(other) == language);
        string number = same ? $" #{track.Index}" : "";
        string marker = track.IsExternal ? " 外挂" : "";
        if (name.Length > 0)
        {
            if (!same && !track.IsExternal && name != Code(track))
                yield return $"{name} {Code(track)}".Trim();
            yield return name + marker + number;
            yield return shortName + marker + number;
            if (language.Length > 0) yield return language + marker + number;
        }
        yield return $"{(track.IsExternal ? "外挂" : track.Type == "Audio" ? "音轨" : "字幕")} #{track.Index}";
    }

    private static string Code(MediaTrack? track) => track?.Codec?.Trim().ToLowerInvariant() switch
    {
        "h264" or "avc1" or "avc" => "H.264",
        "h265" or "hevc" or "hev1" or "hvc1" => "HEVC",
        "ac3" => "AC-3",
        "eac3" => "E-AC-3",
        "truehd" => "TrueHD",
        "subrip" => "SRT",
        "hdmv_pgs_subtitle" or "pgssub" => "PGS",
        "dvd_subtitle" => "VobSub",
        "dts" or "dca" => track.Profile?.ToUpperInvariant() switch
        {
            "DTS-HD MA" => "DTS-HD MA",
            "DTS-HD HRA" => "DTS-HD HRA",
            _ => "DTS"
        },
        "unknown" or "none" or null => "",
        var codec => codec.ToUpperInvariant()
    };

    private static string Layout(MediaTrack? audio)
    {
        string? layout = audio?.ChannelLayout?.Split('(')[0].Trim().ToLowerInvariant();
        return layout switch
        {
            "mono" => "1.0",
            "stereo" => "2.0",
            { Length: > 0 and <= 7 } when layout.Contains('.') && layout.All(c => char.IsAsciiDigit(c) || c == '.') => layout,
            // A channel count alone doesn't establish which channels are present.
            _ when audio?.Channels is > 0 => $"{audio.Channels} 声道",
            _ => ""
        };
    }
}
