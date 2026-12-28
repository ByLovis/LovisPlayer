using System.Security.Cryptography;
using System.Text;
using LovisPlayer.Playback;

namespace LovisPlayer.Desktop.Services;

internal sealed record PlayItem(string Title, string Path, LibrarySource? Source = null, MediaItem? Media = null)
{
    public IReadOnlyList<string> Subtitles { get; init; } = [];
    public bool ExcludeFromHistory { get; private init; }
    public bool IsTest { get; init; }
    public bool Restart { get; init; }
    public string? Version { get; init; }
    public string? CachedPosterTag { get; init; }
    public StreamSelection Streams { get; init; }
    public string Key => $"{Source?.Key}/{Path}";
    public string RuleKey => Media?.SeriesId != null ? $"{Source?.Key}/series/{Media.SeriesId}" :
        Source?.Kind == SourceKind.Emby ? Key :
        Source != null ? $"{Source.Key}/folder/{FileLibrary.Parent(Path)}" :
        FileLibrary.IsStream(Path) ? StreamRuleKey(Path) : "folder/" + System.IO.Path.GetDirectoryName(Path);

    internal static string StreamRuleKey(string address) =>
        "stream/" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(address)));

    public static PlayItem Direct(string path, bool rememberStream = false)
    {
        if (FileLibrary.IsStream(path))
        {
            var uri = new Uri(path);
            // Signed endpoints often put opaque credentials in the final path segment.
            var title = uri.DnsSafeHost;
            if (uri.Query.Length == 0 && FileLibrary.IsMedia(path))
            {
                string name = Uri.UnescapeDataString(System.IO.Path.GetFileName(uri.AbsolutePath));
                if (name.Length is > 0 and <= 110 && !name.Any(char.IsControl)) title = name;
            }
            return new(title, path) { ExcludeFromHistory = !rememberStream };
        }
        return new(System.IO.Path.GetFileName(path.TrimEnd('\\', '/')), path);
    }

    public static PlayItem FromEntry(LibrarySource source, LibraryEntry entry) =>
        new(entry.Title, entry.Path, source)
        {
            Subtitles = entry.Subtitles,
            CachedPosterTag = source.Kind == SourceKind.PikPak ? PikPakArtwork.CacheTag(source, entry) : null
        };

    public static PlayItem FromEmby(LibrarySource source, MediaItem media) => new(media.FullTitle, media.Id, source, media);
}

internal sealed record SubtitleFile(string Address, string Title, string Language, bool Default, int? Index = null)
{
    internal const string NetworkTitle = "网络字幕";
}

/// <summary>Playback resources and progress tracking belong to exactly one video in the queue.</summary>
internal sealed class MediaSession(PlayerServices app, PlayItem item) : IAsyncDisposable
{
    private MediaRelay? _relay;
    private EmbyClient? _client;
    private ProgressReporter? _reporter;
    private bool _syncWarning, _interrupted, _rewound;
    private (double Target, long Restarts)? _rewind;
    private double _lastSave;
    private double _lastReport;
    private ProgressState? _lastState;
    private readonly Dictionary<int, int> _externalSubtitleIndex = [];
    private (int Id, int Index)? _externalAudio;
    private bool? _subtitleOverride = item.Streams.SubtitleIndex is { } index ? index >= 0 : null;

    public PlayItem Item { get; private set; } = item;
    public MediaItem? Media { get; private set; } = item.Media;
    public PlaybackTicket? Ticket { get; private set; }
    public string Address { get; private set; } = "";
    public double ResumeAt { get; private set; }
    public int? LastHttpError => _relay?.LastError;
    public List<SubtitleFile> Subtitles { get; } = [];
    public bool SyncWarning => Volatile.Read(ref _syncWarning);
    public bool IsRemote { get; private set; }
    private PlaybackBytes? _playbackBytes;
    internal PlaybackBytes? Buffer => _playbackBytes;
    internal bool HasPlaybackStore => _playbackBytes != null;
    internal bool HasPlaybackBuffer => _playbackBytes is { Length: > 0 };
    internal BufferedAudio? AudioBuffer { get; private set; }
    internal BufferedSubtitles BufferedSubtitles { get; } = new(app.Log);
    internal DiskBufferClock? DiskClock { get; private set; }
    private PlaybackSnapshot? _sample, _withDisk;
    private long _diskLoad, _diskRestart, _diskGeneration;
    private DiagnosticEvent? _lastDiskStatus;

    private PlaybackBytes NewBuffer()
    {
        _playbackBytes = new(Math.Clamp(app.Settings.Player.CacheLimitMiB + 16, 32, 96),
            app.Settings.Player.CacheLimitMiB, app.Settings.Player.DiskCache);
        if (_playbackBytes.Disk != null) DiskClock = new(_playbackBytes);
        AudioBuffer = new(_playbackBytes, app.Log);
        return _playbackBytes;
    }

    internal void UpdateDiskClock(PlaybackSnapshot native)
    {
        if (DiskClock == null || Buffer?.Disk is not { } disk) return;
        _sample = _withDisk = null;
        _diskLoad = native.LoadId;
        _diskRestart = native.RestartCount;
        _diskGeneration = disk.Generation;
        if (native.Started && !native.Seeking)
        {
            var status = disk.Available ? DiagnosticEvent.DiskCacheActive :
                disk.Failed ? DiagnosticEvent.DiskCacheFailed : DiagnosticEvent.DiskCacheUnavailable;
            if (_lastDiskStatus != status)
            {
                app.Log.Write(status, native.LoadId);
                _lastDiskStatus = status;
            }
        }
        DiskClock.Update(native);
    }

    // Keep the engine's starvation flags and its native queue independent
    // from the relay's read-ahead. Never substitute an estimated bitrate.
    internal PlaybackSnapshot WithDiskCache(PlaybackSnapshot native)
    {
        if (DiskClock == null || Buffer?.Disk is not { Available: true } disk ||
            native.Seeking || native.LoadId != _diskLoad || native.RestartCount != _diskRestart ||
            disk.Generation != _diskGeneration) return native;
        if (ReferenceEquals(_sample, native) && _withDisk != null) return _withDisk;
        double end = Math.Max(native.Cache.BufferedUntil(native.Position, native.Duration) ?? native.Position,
            DiskClock.ThroughSeconds);
        bool eof = native.Cache.Eof || disk.Written >= disk.Length && end >= native.Duration - .5;
        _sample = native;
        return _withDisk = native with
        {
            Cache = native.Cache with
            {
                Bytes = disk.ForwardBytes,
                Seconds = Math.Max(0, end - native.Position),
                End = end,
                Eof = eof
            }
        };
    }

    // Runs even when playback is paused or no model is loaded. Only prepare
    // media tracks here. Recognition and network translation remain opt-in.
    internal void PrepareTracks(PlaybackSnapshot state, PlaybackTrack? subtitle)
    {
        if (_playbackBytes is not { } bytes || AudioBuffer is not { } audio) return;
        audio.Update(state);
        BufferedSubtitles.Update(bytes, state, subtitle);
        if (!state.Started || state.Seeking) return;
        bool hasAudio = state.Tracks.Any(t => t is { Type: "audio", Selected: true, External: false, Id: > 0 });
        bool hasText = subtitle is { External: false, Translated: false } && SubtitleCue.IsText(subtitle.Codec);
        if (!state.Seekable || !state.CanReadTimeline || !hasAudio && !hasText)
        {
            bytes.SuspendExtraction();
            return;
        }
        if (state.Cache.BufferedUntil(state.Position, state.Duration) is not { } end) return;
        double ready = end;
        if (hasAudio) ready = Math.Min(ready, audio.ThroughSeconds);
        if (hasText) ready = Math.Min(ready, BufferedSubtitles.ThroughSeconds);
        bytes.TrackExtraction(state.Position, end, ready);
    }

    public int PlaybackThreads { get; private set; } = 1;
    public int ParallelPeak => _relay?.ParallelPeak ?? 0;
    public int ParallelCompleted => _relay?.ParallelCompleted ?? 0;
    public bool ParallelFallback => _relay?.ParallelFallback == true;
    public string? ParallelReason => _relay?.ParallelReason;
    public long? Received => _relayedMedia ? _relay?.MediaBytesReceived : null;
    private bool _relayedMedia;
    public long PreloadedBytes => _relay?.PreloadedBytes ?? 0;
    public bool PreloadRejected => _relay?.PreloadRejected == true;

    public Task<long> PreloadAsync(long budget, Func<bool> defer, CancellationToken ct) =>
        _relay != null && Ticket is { Transcoding: false } && Media?.IsEpisode == true
            ? _relay.PreloadAsync(Address, budget, defer, ct)
            : Task.FromResult(0L);

    public async Task PrepareAsync(CancellationToken ct, int? playbackThreads = null)
    {
        PlaybackThreads = Math.Clamp(playbackThreads ?? Item.Source?.PlaybackThreads ?? 1, 1, LibrarySource.MaxPlaybackThreads);
        var history = app.Settings.History.FirstOrDefault(x => x.Key == Item.Key);
        ResumeAt = history?.Resume ?? 0;
        if (Item.Source is { Kind: SourceKind.Emby } server)
        {
            _client = app.ClientFor(server);
            // Read the handoff before the HTTP call. A late Stop response can otherwise
            // make an already in-flight metadata response look fresh.
            var recent = app.PendingResume(_client, Item.Path);
            Media = await _client.ItemAsync(Item.Path, ct);
            Item = Item with { Media = Media, Title = Media.FullTitle };
            ResumeAt = app.Settings.ReportProgress ? Media.Resume :
                history?.Resume ?? (server.IsFnTv ? 0 : Media.Resume);
            if (history?.Interrupted == true && history.Resume > 0 && Media.Resume == 0 && Media.UserData?.Played != true)
                ResumeAt = history.Resume;
            if (recent.HasValue && app.Settings.ReportProgress) ResumeAt = recent.Value;
            // A one-second FnTV episode bookmark denotes playback from the beginning.
            if (server.IsFnTv && Media.IsEpisode && ResumeAt == 1) ResumeAt = 0;
            Ticket = await _client.PrepareAsync(Media, Item.Version, app.Settings.VersionPreference, ct, Item.Streams,
                app.Settings.VersionFor(server, Media));
            ct.ThrowIfCancellationRequested();
            if (Ticket.Source.Container?.Equals("iso", StringComparison.OrdinalIgnoreCase) == true && !Ticket.Transcoding)
                throw new InvalidDataException("远程 ISO 请先挂载为 Windows 共享或下载到本机，再打开镜像。");
            _relay = app.CreateRelay();
            string? extension = Ticket.Transcoding ? "m3u8" : Ticket.Source.Container?.Split(',').FirstOrDefault();
            if (Ticket.Transcoding) PlaybackThreads = 1;
            Address = _relay.Register(Ticket.Media, extension, playbackBytes: Ticket.Transcoding ? null : NewBuffer(),
                playbackThreads: PlaybackThreads);
            foreach (var ext in Ticket.Subtitles)
                Subtitles.Add(new(_relay.Register(ext.Media, ext.Extension, subtitle: true), ext.Label, ext.Language, ext.Default, ext.Index));
        }
        else
        {
            if (OpenRequest.IsLocalMetadata(Item.Path))
                throw new ArgumentException("不支持打开本地 XML 或 JSON 文件。");
            FileResource video;
            if (Item.Source != null) video = await app.Files.ResolveAsync(Item.Source, Item.Path, ct);
            else if ((FileLibrary.IsStream(Item.Path) ? new Uri(Item.Path).AbsolutePath : Item.Path).EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
                video = await app.Files.ResolveStreamFileAsync(new(Item.Path), ct);
            else video = new(Item.Path);
            ct.ThrowIfCancellationRequested();
            Address = Register(video, Item.Path);
            if (Item.Source?.Kind != SourceKind.Folder || FileLibrary.IsStream(Address))
            {
                foreach (string sub in Item.Subtitles.Take(24))
                {
                    // File sources can require a round trip per subtitle. Resolve these only after first frame.
                    string title = FileLibrary.IsStream(sub) ? SubtitleFile.NetworkTitle :
                        System.IO.Path.GetFileNameWithoutExtension(FileLibrary.DisplayPath(Item.Source, sub));
                    Subtitles.Add(new(sub, title, "und", Item.Subtitles.Count == 1));
                }
            }
        }
        // A direct video can still use the relay for authenticated subtitles later.
        _relayedMedia = _relay != null;
        IsRemote = await IsRemoteAsync(Address, ct);
        if (Item.Restart || Item.IsTest || !app.Settings.Player.Resume) ResumeAt = 0;
    }

    // Use the resolved input. A local .strm can point at HTTP, and extended Windows paths
    // such as \\?\C:\... use a UNC-like prefix even when the drive is local.
    internal static async Task<bool> IsRemoteAsync(string address, CancellationToken ct)
    {
        if (address.Contains("://", StringComparison.Ordinal) && Uri.TryCreate(address, UriKind.Absolute, out var uri))
        {
            if (!uri.IsFile) return true;
            address = uri.LocalPath;
        }
        if (address.StartsWith(@"\\?\", StringComparison.Ordinal) || address.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            address = address[4..];
            if (address.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase)) return true;
        }
        if (address.StartsWith(@"\\", StringComparison.Ordinal) || address.StartsWith("//", StringComparison.Ordinal)) return true;
        if (address.Length < 3 || address[1] != ':') return false;
        return await Task.Run(() =>
        {
            try { return new DriveInfo(address[..3]).DriveType == DriveType.Network; }
            catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return false; }
        }, ct).WaitAsync(ct);
    }

    public async Task<string> ResolveSubtitleAsync(SubtitleFile file, CancellationToken ct)
    {
        if (Item.Source == null || Item.Source.Kind == SourceKind.Emby) return file.Address;
        var resource = await app.Files.ResolveAsync(Item.Source, file.Address, ct);
        ct.ThrowIfCancellationRequested();
        return Register(resource, file.Address, subtitle: true);
    }

    private string Register(FileResource file, string originalPath, bool subtitle = false)
    {
        bool share = !subtitle && Uri.TryCreate(file.Address, UriKind.Absolute, out var uri) &&
            Endpoints.IsWeb(uri) && !FileLibrary.IsPlaylist(uri.AbsolutePath) &&
            !uri.AbsolutePath.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase);
        if (!subtitle && (!share || file.Transcoded)) PlaybackThreads = 1;
        if (!share && !file.RequiresRelay) return file.Address;
        _relay ??= app.CreateRelay();
        return _relay.RegisterFile(file, Path.GetExtension(originalPath), subtitle, playbackBytes: share ? NewBuffer() : null,
            playbackThreads: share ? PlaybackThreads : 1);
    }

    public DanmuQuery? CommentQuery(bool allowFileNames)
    {
        if (Item.IsTest || Item.Path.Contains("://", StringComparison.Ordinal) || FileLibrary.IsStream(Item.Path)) return null;
        if (Item.Source?.Kind == SourceKind.Emby) return Media == null ? null : DanmuQuery.FromMedia(Media);
        // Never use EXTINF labels (which can contain arbitrary data), directory names or resolved/signed addresses.
        if (!allowFileNames || !FileLibrary.IsMedia(Item.Path)) return null;
        return DanmuQuery.FromFileTitle(Path.GetFileName(FileLibrary.DisplayPath(Item.Source, Item.Path)));
    }

    public void LinkSubtitle(int playerId, int serverIndex) => _externalSubtitleIndex[playerId] = serverIndex;
    public int? SubtitleIndex(PlaybackTrack track) => track.External
        ? _externalSubtitleIndex.TryGetValue(track.Id, out int index) ? index : null : track.FfmpegIndex;

    public Task<SubtitleCue[]> ReadEmbeddedAsync(PlaybackTrack track, int? edition, CancellationToken ct,
        RelayResponseInfo? response = null)
    {
        ct.ThrowIfCancellationRequested();
        if (Ticket != null)
        {
            if (_relay == null || _client == null || track.FfmpegIndex is not { } index)
                throw new InvalidDataException("此版本无法提取内封字幕，请选择外挂文字字幕。");
            var stream = _client.SubtitleStream(Ticket, index);
            return _relay.ReadTrackAsync(stream, "srt", response, address => SubtitleReader.ReadFileAsync(address, 1, ct));
        }
        return SubtitleReader.ReadFileAsync(Address, track.Id, ct, edition);
    }

    public Task<float[]> ReadAudioWindowAsync(PlaybackTrack audio, double start, double duration,
        CancellationToken ct, double mediaDuration = 0, int? edition = null)
    {
        ct.ThrowIfCancellationRequested();
        // The auxiliary decoder never gets an HTTP URL. In particular a cache miss
        // is not permission to open a second stream against the media server.
        if (_playbackBytes == null && FileLibrary.IsStream(Address))
            throw new InvalidDataException("此网络流无法共享音频缓存，无法预读音轨。");
        if (AudioBuffer is { } prepared) return prepared.ReadAsync(audio, start, duration, ct, mediaDuration, edition);
        return CaptionAudio.ReadAsync(_playbackBytes == null ? Address : "", audio.Id, audio.FfmpegIndex,
            start, duration, ct, mediaDuration, _playbackBytes, edition);
    }

    public string? SubtitleContext()
    {
        // Exclude local filenames, EXTINF labels, file paths, server addresses and API tokens.
        if (Item.Source is not { Kind: SourceKind.Emby } server || Media is not { } media) return null;
        string? Safe(string? value, int length = 120)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Contains("://") || value.Contains('\\') ||
                server.Secret.Length > 0 && value.Contains(server.Secret, StringComparison.Ordinal)) return null;
            return value[..Math.Min(length, value.Length)].Trim();
        }
        return Format.Join(Safe(media.SeriesName), media.EpisodeNumber, Safe(media.Name), Safe(media.OriginalTitle),
            media.Year, Safe(media.Overview, 600));
    }

    public void LinkAudio(int playerId, int serverIndex) => _externalAudio = (playerId, serverIndex);
    public bool AudioChosen { get; set; }
    public bool LocalSubtitleVisibility => _subtitleOverride.HasValue;
    public void EnableSubtitlesForItem() => _subtitleOverride = true;
    public bool SubtitlesEnabled
    {
        get => _subtitleOverride ?? app.Settings.Player.Subtitles;
        set
        {
            if (_subtitleOverride.HasValue) _subtitleOverride = value;
            else app.Settings.Player.Subtitles = value;
        }
    }

    public InitialTracks? InitialTracks
    {
        get
        {
            if (Ticket == null) return null;
            var choice = Item.Streams;
            bool externalAudio = Ticket.Audio != null;
            bool externalSubtitle = choice.SubtitleIndex >= 0 && Subtitles.Any(t => t.Index == choice.SubtitleIndex);
            // A transcoder remaps stream numbers. Its selection is negotiated
            // through PlaybackInfo, never applied to the remuxed ffmpeg tracks.
            return new InitialTracks(
                Ticket.Transcoding || externalAudio ? null : choice.AudioIndex,
                Ticket.Transcoding || externalSubtitle || choice.SubtitleIndex < 0 ? null : choice.SubtitleIndex,
                _subtitleOverride, externalAudio, externalSubtitle);
        }
    }

    public string RegisterAudio(ExternalAudio track) =>
        _relay?.Register(track.Media) ?? throw new OperationCanceledException();

    public ChapterTimeline Chapters(PlaybackSnapshot snapshot) =>
        new(snapshot.Chapters, snapshot.Duration, _client, Media, Ticket?.Source);

    public SkipController Skips(PlaybackSnapshot snapshot)
    {
        var player = app.Settings.Player;
        var chapters = snapshot.Chapters.Where(c => c.Seconds is >= 0 and < 1e9)
            .Select(c => new MediaChapter { Name = c.Name, StartPositionTicks = (long)(c.Seconds * TimeSpan.TicksPerSecond) });
        return new(chapters, snapshot.Duration, app.Settings.SkipRules.GetValueOrDefault(Item.RuleKey),
            Item.IsTest ? null : new(player.IntroSeconds, player.CreditsSeconds),
            MediaChapter.ForPlayback(Media, Ticket?.Source));
    }

    private void StartReporting(ProgressState state)
    {
        if (_client == null || Ticket == null || !app.Settings.ReportProgress) return;
        _reporter = new(_client, Ticket, state, app.PendingStop(_client));
        _reporter.Failed += () => Volatile.Write(ref _syncWarning, true);
    }

    public void Tick(PlaybackSnapshot snapshot, double clock)
    {
        _playbackBytes?.ConfigureForward(snapshot.Cache.Bytes);
        if (!CanSample(snapshot)) return;
        var state = State(snapshot);
        if (_lastState == null)
        {
            StartReporting(state);
            _lastSave = _lastReport = clock;
        }
        else if (_reporter != null)
        {
            var previous = _lastState;
            string? action = previous.Paused != state.Paused ? (state.Paused ? "Pause" : "Unpause") :
                previous.AudioIndex != state.AudioIndex ? "AudioTrackChange" :
                previous.SubtitleIndex != state.SubtitleIndex ? "SubtitleTrackChange" :
                previous.Speed != state.Speed ? "PlaybackRateChange" :
                previous.Muted != state.Muted || Math.Abs(previous.Volume - state.Volume) > .1 ? "VolumeChange" :
                Math.Abs(previous.Position - state.Position) > 2 || clock - _lastReport >= 10 ? "TimeUpdate" : null;
            if (action != null)
            {
                _reporter.Update(action, state);
                _lastReport = clock;
            }
        }
        _lastState = state;
        if (clock - _lastSave >= 15 && !state.Paused)
        {
            Save(state);
            _lastSave = clock;
        }
    }

    private ProgressState State(PlaybackSnapshot snapshot)
    {
        var audio = snapshot.Tracks.FirstOrDefault(t => t.Type == "audio" && t.Selected);
        var sub = snapshot.Tracks.FirstOrDefault(t => t is { Type: "sub", Selected: true, Secondary: false });
        int? audioIndex = audio?.FfmpegIndex;
        int? subIndex = sub?.FfmpegIndex;
        if (Ticket is { Transcoding: true } ticket)
        {
            audioIndex = audio == null ? null : Item.Streams.AudioIndex ?? ticket.Source.DefaultAudioStreamIndex;
            subIndex = sub != null || Item.Streams.SubtitleIndex >= 0 && ticket.Subtitles.Count == 0
                ? Item.Streams.SubtitleIndex ?? ticket.Source.DefaultSubtitleStreamIndex : null;
        }
        if (audio?.External == true)
            audioIndex = _externalAudio is { } linked && linked.Id == audio.Id ? linked.Index : null;
        if (sub?.External == true) subIndex = _externalSubtitleIndex.GetValueOrDefault(sub.Id, -1);
        return new(snapshot.Position, snapshot.Duration, snapshot.Paused, snapshot.Muted, snapshot.Volume,
            snapshot.Speed, audioIndex, SubtitlesEnabled ? subIndex ?? -1 : -1, snapshot.Seekable);
    }

    internal void TrackSeek(double target, long restarts, bool manual) =>
        _rewind = manual && target < 1 ? (target, restarts) : null;

    internal void CancelSeek() => _rewind = null;

    private bool CanSample(PlaybackSnapshot snapshot)
    {
        if (Item.IsTest || !snapshot.Loaded || !snapshot.Started || snapshot.Seeking) return false;
        if (snapshot.Position >= 1)
        {
            _rewind = null;
            _rewound = false;
            return true;
        }
        if (_rewind is not { } seek) return true;
        // mpv may publish a zero time-pos before it has decoded the target. Preserve
        // the previous sample for both history and Emby until the restart arrives.
        if (snapshot.Buffering || snapshot.RestartCount <= seek.Restarts || snapshot.Position < seek.Target - .16 ||
            (snapshot.Paused && snapshot.Position > seek.Target + .16)) return false;
        _rewound = true;
        _rewind = null;
        return true;
    }

    internal void SamplePosition(PlaybackSnapshot snapshot)
    {
        _playbackBytes?.ConfigureForward(snapshot.Cache.Bytes);
        if (!CanSample(snapshot)) return;
        var state = State(snapshot);
        if (_lastState == null) StartReporting(state);
        _lastState = state;
    }

    // A truncated HTTP response may be reported as ordinary EOF by the demuxer.
    // Preserve the last decoded position, never a duration substituted from metadata.
    public void ObserveEnd(PlaybackSnapshot final)
    {
        if (_lastState is { } prior)
            _lastState = prior with { Position = final.Position > 0 ? final.Position : prior.Position };
        else if (final.Position > 0 && !Item.IsTest) _lastState = State(final);
    }

    public void MarkInterrupted() => _interrupted = true;

    public double RecoveryPosition => _lastState is { CanSeek: true, Position: > 0 } state ? state.Position : 0;

    public bool EndedEarly => IsRemote && _lastState is { Duration: > 0 } state &&
        state.Duration - state.Position > Math.Clamp(state.Duration * .02, 1.5, 10);

    private void Save(ProgressState state)
    {
        if (Item.IsTest || Item.ExcludeFromHistory || !app.Settings.KeepHistory || (state.Position < 1 && !_rewound)) return;
        var art = Media != null ? EmbyClient.Artwork(Media, ArtworkType.Thumb, 520) : null;
        app.Settings.Record(new HistoryEntry
        {
            SourceId = Item.Source?.Key,
            ItemId = Item.Path,
            EmbyType = Media?.Type,
            SeriesId = Media?.IsEpisode == true ? Media.SeriesId : null,
            Title = Item.Title,
            PosterType = art?.Type ?? "Primary",
            PosterItem = art?.ItemId,
            PosterTag = art?.Tag ?? Item.CachedPosterTag,
            Seconds = state.Position,
            Duration = state.Duration,
            Interrupted = _interrupted
        });
        app.Save();
    }

    private async Task CompleteAsync(bool finished)
    {
        if (_lastState is not { } state) return;
        _lastState = null;
        if (finished && state.Duration > 0) state = state with { Position = state.Duration };
        else if (_rewound && state.Position < 1) state = state with { Position = 0, ConfirmedRewind = true };
        Save(state);
        if (_reporter != null)
        {
            await app.StopReportingAsync(_client!, Item.Path, _reporter, state, _interrupted);
            _reporter = null;
        }
    }

    internal (Task Relay, Task Report) Close(bool finished)
    {
        var relay = _relay;
        _relay = null;
        BufferedSubtitles.Dispose();
        var probe = DiskClock?.StopAsync() ?? Task.CompletedTask;
        DiskClock = null;
        _sample = _withDisk = null;
        var audio = AudioBuffer?.StopAsync() ?? Task.CompletedTask;
        AudioBuffer = null;
        var storage = _playbackBytes?.CloseAsync() ?? Task.CompletedTask;
        _playbackBytes = null;
        var report = CompleteAsync(finished);
        return (Task.WhenAll(relay?.DisposeAsync().AsTask() ?? Task.CompletedTask, audio, storage, probe), report);
    }

    public ValueTask DisposeAsync()
    {
        var (relay, report) = Close(false);
        return new(Task.WhenAll(relay, report));
    }
}
