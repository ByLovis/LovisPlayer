using LovisPlayer.Core;
using Kind = LovisPlayer.Playback.MpvNative.Format;
using Native = LovisPlayer.Playback.MpvNative;

namespace LovisPlayer.Playback;

public sealed partial class MpvPlayer
{
    private PlaybackSnapshot _published = new();
    private PlaybackSnapshot _state = new();
    private string _version = "";
    private bool _tracksDirty;
    private bool _chaptersDirty;
    private bool _diagnosticsDirty;
    private bool _notifyImmediately;
    private long _outputRefreshAt;
    private long _lastNotification;
    private long _voDrops;
    private long _decoderDrops;

    private enum Watched : ulong
    {
        Position = 1, Duration, Paused, Buffering, Seeking, Muted, Seekable, Volume, Speed, Cache, CachePercent,
        Tracks, Chapters, Decoder, Output, DropCount, DecoderDropCount, Eof, Viewport, Aspect, Rotation, PacketOffset
    }

    private void Subscribe()
    {
        void Watch(Watched tag, string name, Kind type) =>
            Native.Check(Native.Observe(_handle, (ulong)tag, name, type));

        Watch(Watched.Position, "time-pos", Kind.Double);
        Watch(Watched.PacketOffset, "stream-pos", Kind.Int64);
        Watch(Watched.Duration, "duration", Kind.Double);
        Watch(Watched.Paused, "pause", Kind.Flag);
        Watch(Watched.Buffering, "paused-for-cache", Kind.Flag);
        Watch(Watched.Seeking, "seeking", Kind.Flag);
        Watch(Watched.Muted, "mute", Kind.Flag);
        Watch(Watched.Seekable, "seekable", Kind.Flag);
        Watch(Watched.Volume, "volume", Kind.Double);
        Watch(Watched.Speed, "speed", Kind.Double);
        Watch(Watched.Cache, "demuxer-cache-state", Kind.Node);
        Watch(Watched.CachePercent, "cache-buffering-state", Kind.Int64);
        Watch(Watched.Tracks, "track-list", Kind.None);
        Watch(Watched.Tracks, "aid", Kind.Text);
        Watch(Watched.Tracks, "vid", Kind.Text);
        Watch(Watched.Tracks, "secondary-sid", Kind.Text);
        Watch(Watched.Tracks, "sid", Kind.Text);
        Watch(Watched.Chapters, "chapter-list", Kind.None);
        Watch(Watched.Decoder, "hwdec-current", Kind.None);
        Watch(Watched.Decoder, "video-params/gamma", Kind.Text);
        Watch(Watched.Decoder, "video-params/colormatrix", Kind.Text);
        Watch(Watched.Decoder, "audio-out-params/format", Kind.Text);
        Watch(Watched.Decoder, "current-ao", Kind.Text);
        Watch(Watched.Output, "video-target-params/gamma", Kind.Text);
        Watch(Watched.Output, "video-target-params/primaries", Kind.Text);
        Watch(Watched.Output, "video-target-params/pixelformat", Kind.Text);
        Watch(Watched.DropCount, "frame-drop-count", Kind.Int64);
        Watch(Watched.DecoderDropCount, "decoder-frame-drop-count", Kind.Int64);
        Watch(Watched.Eof, "eof-reached", Kind.Flag);
        Watch(Watched.Viewport, "osd-dimensions", Kind.Node);
        Watch(Watched.Aspect, "video-dec-params/aspect", Kind.Double);
        Watch(Watched.Rotation, "video-dec-params/rotate", Kind.Int64);
    }

    private PlaybackSnapshot BlankState(long id) => new()
    {
        LoadId = id,
        Volume = Native.Number(_handle, "volume"),
        Speed = Native.Number(_handle, "speed"),
        Muted = Native.Flag(_handle, "mute"),
        Diagnostics = BasicDiagnostics()
    };

    private void InitializeFileState()
    {
        _decoderDrops = _voDrops = 0;
        var editions = ReadEditions();
        _state = BlankState(_state.LoadId) with
        {
            Loaded = true,
            Viewport = Native.Read(_handle, "osd-dimensions", VideoViewport.Read),
            DecodedAspect = Native.Number(_handle, "video-dec-params/aspect"),
            Rotation = (int)Native.Number(_handle, "video-dec-params/rotate"),
            Duration = Math.Max(0, Native.Number(_handle, "duration")),
            Position = Math.Max(0, Native.Number(_handle, "time-pos")),
            PacketOffset = Native.Read<long?>(_handle, "stream-pos", static node =>
                node.Kind == Kind.Int64 && node.Int64 >= 0 ? node.Int64 : null),
            Seekable = Native.Flag(_handle, "seekable"),
            Paused = Native.Flag(_handle, "pause"),
            Buffering = Native.Flag(_handle, "paused-for-cache"),
            Seeking = Native.Flag(_handle, "seeking"),
            Cache = Native.Read(_handle, "demuxer-cache-state", PlaybackCache.Read),
            CachePercent = Native.Read<int?>(_handle, "cache-buffering-state", static node =>
                node.Kind == Kind.Int64 ? (int)Math.Clamp(node.Int64, 0, 100) : null),
            Editions = editions,
            LinearMatroska = editions.Length > 1 && _current?.Input is { IsDisc: false } && Native.LinearMatroska(_handle)
        };
        _tracksDirty = _chaptersDirty = _diagnosticsDirty = _notifyImmediately = true;
        FlushState();
    }

    private PlaybackEdition[] ReadEditions()
    {
        int? current = Native.CurrentEdition(_handle);
        return Native.Read(_handle, "edition-list", node => node.ConvertArray((item, index) =>
        {
            int id = item["id"].Kind == Kind.Int64 ? (int)item["id"].Int64 : index;
            string title = item["title"].Text;
            if (string.IsNullOrWhiteSpace(title)) title = $"标题 {id + 1}";
            if (title.StartsWith("title: ", StringComparison.OrdinalIgnoreCase))
                title = "标题 " + title[7..].Replace(".000)", ")", StringComparison.Ordinal);
            return new PlaybackEdition(id, title, current == id);
        }).Where(edition => !string.Equals(edition.Name, "Disc Menu", StringComparison.OrdinalIgnoreCase)).ToArray());
    }

    private void OnProperty(Watched key, Native.Property p)
    {
        if (key is Watched.Volume or Watched.Speed or Watched.Muted or Watched.Paused)
        {
            _state = key switch
            {
                Watched.Volume => _state with { Volume = p.Number },
                Watched.Speed => _state with { Speed = p.Number },
                Watched.Muted => _state with { Muted = p.Flag },
                _ => _state with { Paused = p.Flag }
            };
            _notifyImmediately = true;
            if (key == Watched.Paused && p.Flag && _state.Loaded) _diagnosticsDirty = true;
            return;
        }
        if (!_state.Loaded || _current?.Entry != _startedEntry) return;

        switch (key)
        {
            case Watched.Viewport:
                _state = _state with { Viewport = VideoViewport.Read(p.NodeValue) };
                break;
            case Watched.Aspect:
                _state = _state with { DecodedAspect = p.Number };
                break;
            case Watched.Rotation:
                _state = _state with { Rotation = (int)p.Integer };
                break;
            case Watched.Eof:
                if (_current.Input is { IsDisc: true } disc && disc.Path.StartsWith("dvd://", StringComparison.Ordinal))
                {
                    _current.DvdEof = p.Flag;
                    _current.DvdEndCheckAt = 0;
                }
                break;
            case Watched.Position:
                if (p.Kind == Kind.Double) _state = _state with { Position = Math.Max(p.Number, 0) };
                break;
            case Watched.PacketOffset:
                _state = _state with { PacketOffset = p.Kind == Kind.Int64 && p.Integer >= 0 ? p.Integer : null };
                break;
            case Watched.Duration:
                _state = _state with { Duration = Math.Max(p.Number, 0) };
                break;
            case Watched.Buffering:
                _state = _state with { Buffering = p.Flag };
                _notifyImmediately = true;
                break;
            case Watched.Seeking:
                _state = _state with { Seeking = p.Flag, PacketOffset = p.Flag ? null : _state.PacketOffset };
                _notifyImmediately = true;
                break;
            case Watched.Seekable:
                _state = _state with { Seekable = p.Flag };
                break;
            case Watched.Cache:
                var cache = PlaybackCache.Read(p.NodeValue);
                if (_state.Cache != cache) _state = _state with { Cache = cache };
                break;
            case Watched.CachePercent:
                _state = _state with { CachePercent = p.Kind == Kind.Int64 ? (int)Math.Clamp(p.Integer, 0, 100) : null };
                break;
            case Watched.Tracks:
                _tracksDirty = true;
                break;
            case Watched.Chapters:
                _chaptersDirty = true;
                break;
            case Watched.Decoder:
            case Watched.Output:
                _diagnosticsDirty = true;
                break;
            case Watched.DropCount:
            case Watched.DecoderDropCount:
                if (key == Watched.DropCount) _voDrops = p.Integer;
                else _decoderDrops = p.Integer;
                _state = _state with { Diagnostics = _state.Diagnostics with { DroppedFrames = _voDrops + _decoderDrops } };
                break;
        }
    }

    private void FlushState()
    {
        if (_outputRefreshAt != 0 && Environment.TickCount64 >= _outputRefreshAt)
        {
            _outputRefreshAt = 0;
            _diagnosticsDirty = true;
        }

        if (_tracksDirty && _state.Loaded)
        {
            int.TryParse(Native.Get(_handle, "secondary-sid"), out int secondary);
            var tracks = Native.Read(_handle, "track-list", node => node.ConvertArray((item, _) =>
            {
                var fields = item.Fields();
                Native.Node Field(string name) => fields.GetValueOrDefault(name);
                string language = Field("lang").Text;
                string title = Field("title").Text;
                if (title.Contains("://", StringComparison.Ordinal)) title = "";
                return new PlaybackTrack((int)Field("id").Int64, Field("type").Text, title,
                    language == "und" ? "" : language, Field("codec").Text, Field("selected").Flag,
                    Field("external").Flag,
                    Field("ff-index").Kind == Kind.Int64 ? (int)Field("ff-index").Int64 : null,
                    secondary > 0 && Field("type").Text == "sub" && Field("id").Int64 == secondary)
                {
                    Translated = Field("type").Text == "sub" && _current?.Translation?.Id == Field("id").Int64,
                    Profile = Field("codec-profile").Text,
                    DolbyVisionProfile = Field("dolby-vision-profile").Int64 is > 0 and <= 127
                        ? (int)Field("dolby-vision-profile").Int64 : null,
                    AlbumArt = Field("albumart").Flag
                };
            }));
            if (!_state.Tracks.SequenceEqual(tracks))
            {
                _state = _state with { Tracks = tracks };
                _notifyImmediately = true;
            }
        }

        if (_chaptersDirty && _state.Loaded)
        {
            var chapters = Native.Read(_handle, "chapter-list", node => node.ConvertArray(static (item, index) =>
            {
                string title = item["title"].Text;
                return new PlaybackChapter(item["time"].Number,
                    string.IsNullOrWhiteSpace(title) ? $"章节 {index + 1}" : title);
            }));
            _state = _state with { Chapters = chapters };
            _notifyImmediately = true;
        }

        if (_diagnosticsDirty)
        {
            var diagnostics = _state.Loaded ? ReadDiagnostics() : BasicDiagnostics();
            if (diagnostics != _state.Diagnostics)
            {
                _state = _state with { Diagnostics = diagnostics };
                _notifyImmediately = true;
            }
        }
        CheckDvdEnd();
        Publish(_notifyImmediately);
        _tracksDirty = _chaptersDirty = _diagnosticsDirty = _notifyImmediately = false;
    }

    private void Publish(bool immediate)
    {
        if (ReferenceEquals(_state, _published)) return;
        Volatile.Write(ref _published, _state);
        long now = Environment.TickCount64;
        if (!immediate && now - _lastNotification < 80 && !_state.Paused) return;
        _lastNotification = now;
        Notify(Changed, _state);
    }

    private PlaybackDiagnostics BasicDiagnostics() => new()
    {
        Display = _display,
        Version = _version,
        HdrStatus = _profile.Status(_display)
    };

    private PlaybackDiagnostics ReadDiagnostics()
    {
        string Get(string name) => Native.Get(_handle, name) ?? "";
        string vo = Get("current-vo");
        string gpu = Get("current-gpu-context");
        string decoder = Get("hwdec-current");
        string codec = Get("video-format");
        int width = (int)Native.Number(_handle, "width");
        int height = (int)Native.Number(_handle, "height");
        int sampleRate = (int)Native.Number(_handle, "audio-out-params/samplerate");
        string audioOutput = Get("current-ao");
        var input = ReadColor("video-params");

        return BasicDiagnostics() with
        {
            Renderer = Format.Join(vo, gpu.Length == 0 ? null : gpu.ToUpperInvariant()),
            HdrStatus = vo == "gpu" ? "兼容渲染 · 请核对输出色彩" : _profile.Status(_display),
            AudioCodec = Get("audio-codec-name").ToUpperInvariant(),
            AudioOutput = PlaybackDiagnostics.DescribeAudioOutput(audioOutput, Get("audio-out-params/format"),
                Get("audio-out-params/hr-channels"), sampleRate),
            MasteringPeak = Native.Number(_handle, "video-params/max-luma"),
            MaxCll = Native.Number(_handle, "video-params/max-cll"),
            MaxFall = Native.Number(_handle, "video-params/max-fall"),
            Decoder = decoder is "no" or "" ? (codec.Length > 0 ? "软件解码" : "") : decoder,
            Codec = codec.ToUpperInvariant(),
            Resolution = width > 0 && height > 0 ? $"{width} × {height}" : "",
            InputColor = input.Matrix == "dolbyvision" ? Format.Join("Dolby Vision", input.Label) : input.Label,
            InputTransfer = input.Transfer,
            InputMatrix = input.Matrix,
            OutputColor = ReadColor("video-target-params").Label,
            Fps = Native.Number(_handle, "container-fps"),
            DroppedFrames = _voDrops + _decoderDrops
        };
    }

    private (string Label, string Transfer, string Matrix) ReadColor(string property) => Native.Read(_handle, property, static node =>
    {
        var fields = node.Fields();
        string transfer = fields.GetValueOrDefault("gamma").Text;
        string primary = fields.GetValueOrDefault("primaries").Text;
        string pixel = fields.GetValueOrDefault("hw-pixelformat").Text;
        if (pixel.Length == 0) pixel = fields.GetValueOrDefault("pixelformat").Text;
        string label = Format.Join(transfer switch
        {
            "pq" => "PQ (HDR)",
            "hlg" => "HLG (HDR)",
            "scrgb" => "scRGB",
            "srgb" => "sRGB",
            _ => transfer.ToUpperInvariant()
        }, primary.ToUpperInvariant(), pixel);
        return (label, transfer, fields.GetValueOrDefault("colormatrix").Text);
    });
}
