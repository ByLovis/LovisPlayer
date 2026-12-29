namespace LovisPlayer.Core;

public sealed class WebMedia(Uri address, IReadOnlyDictionary<string, string>? headers = null)
{
    public Uri Address { get; } = address;
    public IReadOnlyDictionary<string, string> Headers { get; } = headers ?? System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty;
}

public sealed record ExternalSubtitle(WebMedia Media, string Label, string Language, string Extension, bool Default, int Index);
public sealed record ExternalAudio(WebMedia Media, string Label, string Language, int Index);
public sealed record PlaybackTicket(string ItemId, MediaSource Source, string SessionId, WebMedia Media,
    IReadOnlyList<ExternalSubtitle> Subtitles, bool Transcoding)
{
    internal FnTvTracks? FnTracks { get; init; }
    public ExternalAudio? Audio { get; init; }
}
public sealed record ProgressState(double Position, double Duration, bool Paused, bool Muted, double Volume, double Speed,
    int? AudioIndex = null, int? SubtitleIndex = null, bool CanSeek = true)
{
    public bool ConfirmedRewind { get; init; }
}

public sealed partial class EmbyClient
{
    public Task<PlaybackTicket> PrepareAsync(MediaItem item, string? version = null, CancellationToken ct = default) =>
        PrepareAsync(item, version, MediaVersionPreference.ServerOrder, ct);

    public async Task<PlaybackTicket> PrepareAsync(MediaItem item, string? version, MediaVersionPreference preference,
        CancellationToken ct, StreamSelection streams = default, MediaVersionChoice? remembered = null)
    {
        if (_fn != null) return await _fn.PrepareAsync(item, ct).ConfigureAwait(false);
        // Only a user-selected ID is binding. The server may add, remove or deny
        // other versions between fetching item metadata and negotiating playback.
        string? requested = version;
        if (requested == null && item.MediaSources is { Length: > 1 } choices)
            requested = MediaVersions.Preferred(item, choices, preference, remembered)?.Id;
        var profile = new
        {
            Name = "LovisPlayer",
            MaxStreamingBitrate = 1_000_000_000,
            MaxStaticBitrate = 1_000_000_000,
            DirectPlayProfiles = new[] { new { Type = "Video" } },
            TranscodingProfiles = new[]
            {
                new { Type = "Video", Context = "Streaming", Protocol = "hls", Container = "ts",
                    VideoCodec = "h264", AudioCodec = "aac,ac3", MaxAudioChannels = "6", MinSegments = 1 }
            },
            SubtitleProfiles = new[] { "srt", "subrip", "ass", "ssa", "vtt", "webvtt" }
                .Select(f => new { Format = f, Method = "External" })
        };
        Task<PlaybackInfo> NegotiateAsync(string? id) => FetchAsync<PlaybackInfo>(HttpMethod.Post, $"Items/{E(item.Id)}/PlaybackInfo?UserId={E(Server.UserId)}",
            new
            {
                UserId = Server.UserId,
                MediaSourceId = id,
                AudioStreamIndex = streams.AudioIndex,
                SubtitleStreamIndex = streams.SubtitleIndex,
                DeviceProfile = profile,
                IsPlayback = true,
                AutoOpenLiveStream = false,
                MaxStreamingBitrate = 1_000_000_000,
                EnableDirectPlay = true,
                EnableDirectStream = true,
                EnableTranscoding = true,
                AllowVideoStreamCopy = true,
                AllowAudioStreamCopy = true
            }, ct);

        static bool HasError(PlaybackInfo response) =>
            !string.IsNullOrWhiteSpace(response.ErrorCode) && response.ErrorCode != "None";
        static bool Usable(MediaSource? source) => MediaVersions.Usable(source, negotiated: true);

        PlaybackInfo info;
        try
        {
            info = await NegotiateAsync(requested).ConfigureAwait(false);
        }
        catch (ServiceException error) when (version == null && requested != null &&
            error.Status is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone)
        {
            requested = null;
            info = await NegotiateAsync(null).ConfigureAwait(false);
        }

        // A server can filter PlaybackInfo to just the stale, automatically
        // selected ID. Ask once for all versions in that case only. Explicit
        // choices, permission failures and network errors never trigger a retry.
        if (version == null && requested != null &&
            (info.ErrorCode is "NoCompatibleStream" or "MediaSourceNotFound" ||
                (!HasError(info) && !(info.MediaSources ?? []).Any(Usable))))
        {
            requested = null;
            info = await NegotiateAsync(null).ConfigureAwait(false);
        }
        if (HasError(info))
            throw new ServiceException("Emby 未提供可用的播放源，请检查账号的播放权限。");
        var sources = info.MediaSources ?? [];
        var selected = requested == null ? null : sources.FirstOrDefault(s => s?.Id == requested);
        if (version == null && !Usable(selected))
            selected = MediaVersions.Preferred(item, sources, preference, remembered, negotiated: true) ??
                sources.FirstOrDefault(Usable) ?? sources.FirstOrDefault(s => s != null);
        var source = selected ?? throw new ServiceException("未找到可用的媒体版本。");
        var session = !string.IsNullOrEmpty(info.PlaySessionId) ? info.PlaySessionId : Guid.NewGuid().ToString("N");
        bool transcode = source.SupportsDirectPlay == false && source.SupportsDirectStream == false;
        WebMedia media;
        if (transcode)
        {
            if (string.IsNullOrWhiteSpace(source.TranscodingUrl))
                throw new ServiceException("该版本不允许直接播放，服务器也未提供转码流。");
            media = PlaybackMedia(Resolve(source.TranscodingUrl));
        }
        else if (!string.IsNullOrEmpty(source.DirectStreamUrl))
        {
            media = PlaybackMedia(Resolve(source.DirectStreamUrl));
        }
        else
        {
            string query = Endpoints.Query(("Static", "true"), ("MediaSourceId", source.Id),
                ("PlaySessionId", session), ("DeviceId", _deviceId));
            media = PlaybackMedia(new Uri(_root, $"Videos/{E(item.Id)}/stream?{query}"));
        }

        var subtitles = new List<ExternalSubtitle>();
        var captions = EmbyTracks.For(item, source, "Subtitle");
        // A transcode can already contain or render the chosen subtitle. Only
        // import a separate track if the server explicitly requests delivery.
        foreach (var t in captions.Where(t => transcode
                     ? t.Index == streams.SubtitleIndex && t.DeliveryMethod == "External"
                     : t.IsExternal)
                 .OrderByDescending(t => t.Index == streams.SubtitleIndex).Take(32))
        {
            string? ext = EmbyTracks.SubtitleExtension(t);
            if (ext == null) continue;
            try
            {
                Uri address = t.DeliveryUrl is { Length: > 0 } path ? Resolve(path) :
                    new Uri(_root, $"Videos/{E(item.Id)}/{E(source.Id)}/Subtitles/{t.Index}/Stream.{ext}");
                subtitles.Add(new(PlaybackMedia(address), t.DisplayTitle ?? t.Language ?? "外挂字幕",
                    t.Language ?? "und", ext, t.IsDefault || source.DefaultSubtitleStreamIndex == t.Index, t.Index));
            }
            catch (Exception error) when (error is InvalidDataException or UriFormatException)
            {
                // A malformed or untrusted optional track must not block the movie.
            }
        }
        ExternalAudio? audio = null;
        if (!transcode && streams.AudioIndex is { } audioIndex && EmbyTracks.For(item, source, "Audio")
                .FirstOrDefault(t => t.Index == audioIndex) is { IsExternal: true, DeliveryUrl.Length: > 0 } external)
        {
            try
            {
                audio = new(PlaybackMedia(Resolve(external.DeliveryUrl)), external.DisplayTitle ?? "外挂音轨",
                    external.Language ?? "und", audioIndex);
            }
            catch (Exception error) when (error is InvalidDataException or UriFormatException) { }
        }
        return new PlaybackTicket(item.Id, source, session, media, subtitles, transcode) { Audio = audio };
    }

    // Ask Emby to extract just this stream. Never download the whole video again for translation.
    public WebMedia SubtitleStream(PlaybackTicket ticket, int index)
    {
        if (_fn != null || index < 0 || ticket.Transcoding || string.IsNullOrWhiteSpace(ticket.Source.Id))
            throw new InvalidDataException("此版本无法单独提取字幕，请选择外挂文字字幕。");
        var track = ticket.Source.MediaStreams?.FirstOrDefault(t => t is { Type: "Subtitle" } && t.Index == index);
        if (track is { DeliveryMethod: "External", DeliveryUrl.Length: > 0 }) return PlaybackMedia(Resolve(track.DeliveryUrl));
        return PlaybackMedia(new Uri(_root,
            $"Videos/{E(ticket.ItemId)}/{E(ticket.Source.Id)}/Subtitles/{index}/Stream.srt"));
    }

    // The API sometimes returns /emby/... and sometimes /Videos/... behind a reverse proxy.
    private Uri Resolve(string path)
    {
        if (path.Contains('\\') || path.Any(char.IsControl))
            throw new InvalidDataException("Emby 返回了无效的媒体地址。");
        if (Uri.TryCreate(path, UriKind.Absolute, out var absolute) && Endpoints.IsWeb(absolute))
            return absolute;
        if (path.StartsWith("//", StringComparison.Ordinal))
            throw new InvalidDataException("Emby 返回了无效的媒体地址。");
        if (path.StartsWith(_root.AbsolutePath, StringComparison.OrdinalIgnoreCase) && _root.AbsolutePath != "/")
            return Endpoints.Relative(_root, path);
        path = path.TrimStart('/');
        if (path.StartsWith("emby/", StringComparison.OrdinalIgnoreCase)) path = path[5..];
        return Endpoints.Relative(_root, path);
    }

    private WebMedia PlaybackMedia(Uri url)
    {
        if (!Endpoints.IsWeb(url) || url.UserInfo.Length > 0)
            throw new InvalidDataException("Emby 返回了不安全的播放地址。");
        if (!Endpoints.SameOrigin(_root, url))
        {
            // Public CDN URLs can carry their own signatures, never this account's token.
            if (url.Scheme != "https" || SourceLinks.ContainsToken(url, Server.Secret))
                throw new InvalidDataException("外部媒体地址不安全，请检查服务器的直链配置。");
            return new WebMedia(url);
        }
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["X-Emby-Token"] = Server.Secret,
            ["X-Emby-Authorization"] = Identification(_deviceId, Server.UserId)
        };
        return new WebMedia(SourceLinks.WithoutEmbyToken(url, headers), headers);
    }

    public Task ReportAsync(PlaybackTicket ticket, ProgressState state, string kind, CancellationToken ct = default)
    {
        if (_fn != null) return _fn.ReportAsync(ticket, state, kind, ct);
        var action = kind switch { "Start" => "", "Stop" => "/Stopped", _ => "/Progress" };
        var position = double.IsFinite(state.Position) ? Math.Clamp(state.Position, 0, 1_000_000_000) : 0;
        return SendAsync(HttpMethod.Post, "Sessions/Playing" + action, new
        {
            ItemId = ticket.ItemId,
            MediaSourceId = ticket.Source.Id,
            PlaySessionId = ticket.SessionId,
            CanSeek = state.CanSeek,
            IsPaused = state.Paused,
            IsMuted = state.Muted,
            PositionTicks = (long)(position * TimeSpan.TicksPerSecond),
            VolumeLevel = double.IsFinite(state.Volume) ? (int)Math.Clamp(state.Volume, 0, 100) : 0,
            PlaybackRate = double.IsFinite(state.Speed) && state.Speed > 0 ? state.Speed : 1,
            PlayMethod = ticket.Transcoding ? "Transcode" : "DirectStream",
            AudioStreamIndex = state.AudioIndex,
            SubtitleStreamIndex = state.SubtitleIndex,
            EventName = kind is "Start" or "Stop" ? null : kind,
            QueueableMediaTypes = new[] { "Video" }
        }, ct);
    }
}
