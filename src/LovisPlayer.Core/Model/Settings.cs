using System.Text.Json.Serialization;

namespace LovisPlayer.Core;

// Values are serialized as numbers. Keep existing source IDs stable.
public enum SourceKind { Emby, Folder, WebDav, OpenList, Playlist, PikPak }
public enum HdrMode { Auto, Source, ScRgb, Sdr }
// Profiles persist numbers. The previous automatic option (1) included a countdown.
public enum SkipMode { Prompt = 0, Delayed = 1, Off = 2, Auto = 3 }
public enum GlassAppearance { Automatic, Lightweight, Opaque }
public enum DecoderMode { Auto, D3D11, D3D11Copy, Software }

public sealed class PlayerSettings
{
    public string DeviceId { get; set; } = Guid.NewGuid().ToString("N");
    public string? ActiveSourceId { get; set; }
    public List<LibrarySource> Sources { get; set; } = [];
    public List<HistoryEntry> History { get; set; } = [];
    public Dictionary<string, SkipRule> SkipRules { get; set; } = new();
    public PlaybackOptions Player { get; set; } = new();
    public DanmakuOptions Danmaku { get; set; } = new();
    public SubtitleTranslationOptions SubtitleTranslation { get; set; } = new();
    public SpeechRecognitionOptions SpeechRecognition { get; set; } = new();
    public bool KeepHistory { get; set; } = true;
    public bool ReportProgress { get; set; } = true;
    public bool HideWatched { get; set; }
    public bool AutoCheckUpdates { get; set; }
    public bool DiagnosticLoggingEnabled { get; set; } = true;
    public DateTimeOffset? LastUpdateCheckUtc { get; set; }
    public string? LatestReleaseVersion { get; set; }
    // Null follows the viewport until the first explicit choice. Old true values now keep icons visible.
    public bool? SidebarCollapsed { get; set; }
    public bool ShowTitleArt { get; set; } = true;
    public GlassAppearance Appearance { get; set; }
    public MediaVersionPreference VersionPreference { get; set; }
    public Dictionary<string, MediaVersionChoice> VersionChoices { get; set; } = new();
    public int PosterWidth { get; set; } = 162;
    [JsonIgnore] public LibrarySource? ActiveSource => Sources.FirstOrDefault(s => s.Key == ActiveSourceId);

    public void Record(HistoryEntry entry)
    {
        if (!KeepHistory) return;
        History.RemoveAll(h => h.Key == entry.Key);
        History.Insert(0, entry);
        if (History.Count > 200) History.RemoveRange(200, History.Count - 200);
    }

    private static string? VersionKey(LibrarySource source, MediaItem item)
    {
        if (source.Kind != SourceKind.Emby || string.IsNullOrWhiteSpace(item.Id)) return null;
        if (item.IsEpisode && !string.IsNullOrWhiteSpace(item.SeriesId))
            return $"{source.Key}/series/{MediaVersionChoice.Hash(item.SeriesId)}";
        return item.Type is "Movie" or "Episode" ? $"{source.Key}/item/{MediaVersionChoice.Hash(item.Id)}" : null;
    }

    public MediaVersionChoice? VersionFor(LibrarySource source, MediaItem item) =>
        VersionKey(source, item) is { } key ? VersionChoices.GetValueOrDefault(key) : null;

    public void RememberVersion(LibrarySource source, MediaItem item, MediaSource version)
    {
        if (!string.IsNullOrWhiteSpace(version.Id) && VersionKey(source, item) is { } key)
            VersionChoices[key] = MediaVersionChoice.Capture(item, version);
    }

    public void Forget(LibrarySource source)
    {
        Sources.RemoveAll(x => x.Key == source.Key);
        History.RemoveAll(x => x.SourceId == source.Key);
        foreach (var key in SkipRules.Keys.Where(x => x.StartsWith(source.Key + "/", StringComparison.Ordinal)).ToArray())
            SkipRules.Remove(key);
        foreach (var key in VersionChoices.Keys.Where(x => x.StartsWith(source.Key + "/", StringComparison.Ordinal)).ToArray())
            VersionChoices.Remove(key);
        if (ActiveSourceId == source.Key) ActiveSourceId = Sources.FirstOrDefault(s => s.Kind == SourceKind.Emby)?.Key;
    }
}

public sealed record DailyRecommendations(DateOnly Day, bool HideWatched, string[] Ids, int LibrarySize = 0)
{
    public bool Matches(DateOnly day, bool hideWatched) =>
        Day == day && HideWatched == hideWatched && Ids is { Length: > 0 and <= 6 };
}

// The complete settings payload is protected by DPAPI. Passwords for Emby are never persisted.
public sealed class LibrarySource
{
    public const int MaxPlaybackThreads = 8;

    public bool IsFnTv { get; init; }
    public DailyRecommendations? Recommendations { get; set; }
    public string Key { get; init; } = Guid.NewGuid().ToString("N");
    public SourceKind Kind { get; init; }
    public string Name { get; set; } = "";
    public string Address { get; init; } = "";
    public string UserName { get; init; } = "";
    public string ServerId { get; init; } = "";
    public string? DeviceId { get; set; }
    public string UserId { get; init; } = "";
    public string Secret { get; set; } = "";
    public string Root { get; init; } = "/";
    public int PlaybackThreads { get; set => field = Math.Clamp(value, 1, MaxPlaybackThreads); } = 1;
    [JsonIgnore]
    public string TypeName => Kind switch
    {
        SourceKind.Emby => IsFnTv ? "飞牛影视" : "Emby",
        SourceKind.Folder => Address.StartsWith(@"\\", StringComparison.Ordinal) ? "SMB" : "本地目录",
        SourceKind.WebDav => "WebDAV",
        SourceKind.OpenList => "OpenList / AList",
        SourceKind.PikPak => "PikPak",
        SourceKind.Playlist => "M3U",
        _ => ""
    };
    [JsonIgnore]
    public string SafeAddress => Uri.TryCreate(Address, UriKind.Absolute, out var uri) && !uri.IsFile
        ? uri.GetComponents(UriComponents.HostAndPort | UriComponents.Path, UriFormat.Unescaped) : Address;
}

public sealed class PlaybackOptions
{
    public int Volume { get; set; } = 70;
    public bool Mute { get; set; }
    public bool Resume { get; set; } = true;
    public bool AutoNext { get; set; } = true;
    public bool PreloadNextEpisode { get; set; }
    public bool FullScreen { get; set; }
    public bool AlwaysOnTop { get; set; }
    public bool Passthrough { get; set; }
    public HdrMode Hdr { get; set; }
    public DecoderMode Decoder { get; set; }
    public int PeakNits { get; set; }
    public string ToneMapping { get; set; } = "auto";
    public int BufferMb { get; set; } = VideoCachePolicy.DefaultMiB;
    public bool DiskCache { get; set; } = true;
    [JsonIgnore] public int CacheLimitMiB => Math.Clamp(BufferMb, 16, VideoCachePolicy.MaxMiB);
    public int SeekSeconds { get; set; } = 10;
    public SkipMode Skip { get; set => field = Enum.IsDefined(value) ? value : SkipMode.Prompt; }
    public int IntroSeconds { get; set; }
    public int CreditsSeconds { get; set; }
    public bool Subtitles { get; set; } = true;
    public string SubtitleLanguages { get; set; } = "chi,zho,zh,chs,cht,eng,en";
    public string AudioLanguages { get; set; } = "";
    public double SubtitleScale { get; set; } = 1;
    public const int DefaultSubtitlePosition = 96;
    public const int DefaultSecondarySubtitlePosition = 0;
    public int SubtitlePosition { get; set => field = Math.Clamp(value, 0, 100); } = DefaultSubtitlePosition;
    public int SecondarySubtitlePosition { get; set => field = Math.Clamp(value, 0, 100); } = DefaultSecondarySubtitlePosition;
    public bool PlainTextAss { get; set; }
    public double Speed { get; set; } = 1;
}

// Recognition and translation are enabled separately for each item.
public sealed class SpeechRecognitionOptions
{
    public string Model { get; set; } = "";
    public string Language { get; set; } = "";
    public bool CpuOnly { get; set; }
    public bool CacheResults { get; set; }
}

public sealed class DanmakuOptions
{
    public bool Enabled { get; set; } = true;
    public bool AutoLoad { get; set; } = true;
    // Retain the first address under its previous JSON key for single-service profiles.
    public string ApiAddress { get; set; } = "";
    public string[] AdditionalApiAddresses { get; set; } = [];
    [JsonIgnore]
    public string[] ApiAddresses
    {
        get => new[] { ApiAddress }.Concat(AdditionalApiAddresses).Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
        set
        {
            ApiAddress = value.FirstOrDefault() ?? "";
            AdditionalApiAddresses = value.Length > 1 ? value[1..] : [];
        }
    }
    public bool AllowFileNames { get; set; }
    public string UrlTemplate { get; set; } = "";
    public bool UseUrlTemplate { get; set; } = true; // Preserve existing template-only profiles.
    public string BlockedWords { get; set; } = "";
    public double Area { get; set; } = 0.55;
    public double Position { get; set; }
    public double Opacity { get; set; } = 0.88;
    public double Size { get; set; } = 24;
    public double Duration { get; set; } = 8;
    public int MaxRows { get; set; } = 18;
}

public sealed record SkipRule(int IntroSeconds, int CreditsSeconds);

public sealed class HistoryEntry
{
    public string? SourceId { get; init; }
    public string ItemId { get; init; } = "";
    public string? EmbyType { get; init; }
    public string? SeriesId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SeasonId { get; init; }
    public string Title { get; init; } = "";
    public string? PosterTag { get; init; }
    public string PosterType { get; init; } = "Primary";
    public string? PosterItem { get; init; }
    public double Duration { get; init; }
    public double Seconds { get; init; }
    public DateTimeOffset Date { get; init; } = DateTimeOffset.Now;
    [JsonIgnore] public string Key => $"{SourceId}/{ItemId}";
    public bool Interrupted { get; init; }
    [JsonIgnore] public bool Completed => !Interrupted && Duration > 0 && Seconds >= Duration * 0.97;
    [JsonIgnore] public double Resume => !Completed && Seconds >= 3 ? Seconds : 0;
    [JsonIgnore] public string Progress => Completed ? "已看完" : Duration > 0 ? $"{Format.Time(Seconds)} / {Format.Time(Duration)}" : Format.Time(Seconds);
}
