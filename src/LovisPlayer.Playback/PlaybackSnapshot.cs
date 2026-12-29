using LovisPlayer.Core;

namespace LovisPlayer.Playback;

public sealed record PlaybackEnd(long LoadId, string? Error = null)
{
    public bool IsError => Error is not null;
}

public sealed record PlaybackTrack(
    int Id, string Type, string Title, string Language, string Codec, bool Selected, bool External, int? FfmpegIndex,
    bool Secondary = false)
{
    public string Profile { get; init; } = "";
    public int? DolbyVisionProfile { get; init; }
    public bool AlbumArt { get; init; }
    public bool Translated { get; init; }

    public string Label
    {
        get
        {
            string name = string.IsNullOrWhiteSpace(Title)
                ? Type switch { "sub" => $"字幕 {Id}", "audio" => $"音轨 {Id}", _ => $"视频 {Id}" }
                : Title;
            return Format.Join(name, Language, Codec.ToUpperInvariant(), External ? "外挂" : null);
        }
    }
}

public sealed record PlaybackChapter(double Seconds, string Name);
public sealed record PlaybackEdition(int Id, string Name, bool Selected);

public sealed record PlaybackDiagnostics
{
    public string Version { get; init; } = "";
    public string Renderer { get; init; } = "";
    public string Decoder { get; init; } = "";
    public string Codec { get; init; } = "";
    public string Resolution { get; init; } = "";
    public string InputColor { get; init; } = "";
    public string InputTransfer { get; init; } = "";
    public string InputMatrix { get; init; } = "";
    public string OutputColor { get; init; } = "";
    public string HdrStatus { get; init; } = "";
    public string AudioCodec { get; init; } = "";
    public string AudioOutput { get; init; } = "";
    public double MasteringPeak { get; init; }
    public double MaxCll { get; init; }
    public double MaxFall { get; init; }
    public double Fps { get; init; }
    public long DroppedFrames { get; init; }
    public DisplayInfo Display { get; init; } = new();

    // audio-codec-name identifies the decoder's input. Only audio-out-params describes what
    // mpv sends to the device. In passthrough mode the carrier's channel count can be misleading.
    internal static string DescribeAudioOutput(string driver, string format, string channels, int sampleRate)
    {
        if (driver.Length == 0) return "";
        if (driver == "null") return "无音频设备";
        driver = driver.ToUpperInvariant();
        if (format.StartsWith("spdif-", StringComparison.Ordinal))
        {
            string codec = format[6..] switch
            {
                "ac3" => "AC-3",
                "eac3" => "E-AC-3",
                "dtshd" => "DTS-HD",
                "truehd" => "TrueHD",
                var value => value.ToUpperInvariant()
            };
            return Format.Join(driver, "码流直通", codec);
        }
        string sampleType = format.TrimEnd('p');
        string samples = sampleType switch
        {
            "float" => "PCM 32 位浮点",
            "double" => "PCM 64 位浮点",
            "u8" or "s16" or "s32" or "s64" => "PCM " + sampleType.ToUpperInvariant(),
            _ => format.ToUpperInvariant()
        };
        return Format.Join(driver, samples, channels, sampleRate > 0 ? $"{sampleRate} Hz" : null);
    }
}

/// <summary>Physical OSD pixels, including the margins outside the displayed video.</summary>
public readonly record struct VideoViewport(int Width, int Height, int Left, int Top, int Right, int Bottom)
{
    public int PictureWidth => Width - Left - Right;
    public int PictureHeight => Height - Top - Bottom;

    internal static VideoViewport Read(MpvNative.Node node)
    {
        var fields = node.Fields();
        int Field(string name) => (int)fields.GetValueOrDefault(name).Int64;
        return new(Field("w"), Field("h"), Field("ml"), Field("mt"), Field("mr"), Field("mb"));
    }
}

/// <summary>Immutable state published by the mpv event thread. Durations and positions are in seconds.</summary>
public sealed record PlaybackSnapshot
{
    public long LoadId { get; init; }
    public bool Loaded { get; init; }
    /// <summary>mpv has issued PLAYBACK_RESTART for this file. FILE_LOADED alone is too early for codec badges.</summary>
    public bool Started { get; init; }
    /// <summary>PLAYBACK_RESTART events for this load, including restarts after a seek.</summary>
    public long RestartCount { get; init; }
    public bool Paused { get; init; }
    public bool Buffering { get; init; }
    public bool Seeking { get; init; }
    public bool Muted { get; init; }
    public bool Seekable { get; init; }
    public double Position { get; init; }
    // Byte offset of the last packet consumed from the main demuxer.
    internal long? PacketOffset { get; init; }
    public double Duration { get; init; }
    public double Volume { get; init; }
    public double Speed { get; init; } = 1;
    public VideoViewport Viewport { get; init; }
    public double DecodedAspect { get; init; }
    public int Rotation { get; init; }
    public double NativeAspect => Rotation % 180 != 0 && DecodedAspect > 0 ? 1 / DecodedAspect : DecodedAspect;
    public PlaybackCache Cache { get; init; }
    /// <summary>How close mpv is to resuming a stalled stream. Not the buffered fraction of the movie.</summary>
    public int? CachePercent { get; init; }
    public IReadOnlyList<PlaybackTrack> Tracks { get; init; } = [];
    public IReadOnlyList<PlaybackChapter> Chapters { get; init; } = [];
    public IReadOnlyList<PlaybackEdition> Editions { get; init; } = [];
    // Multiple chapter lists can refer to exactly the same MKV packets.
    // Only share them when the active demuxer is the original container.
    internal bool LinearMatroska { get; init; }
    public int? TimelineEdition => Editions.Count > 1 ? Editions.FirstOrDefault(e => e.Selected)?.Id : null;
    public bool CanReadTimeline => Editions.Count <= 1 || LinearMatroska && TimelineEdition >= 0;
    public PlaybackDiagnostics Diagnostics { get; init; } = new();
}
