using System.Threading.Channels;
using LovisPlayer.Playback;

namespace LovisPlayer.Desktop.Services;

// Unshared media uses a fixed budget. For shared media only the actual
// playback boundary limits scheduling, independently of the PCM spool.
internal static class CaptionPrefetch
{
    public const int MaxAhead = 120 / CaptionCache.WindowSeconds - 1;
    public const int PausedAhead = 2;
    public const int Capacity = 80;
    public const int BackgroundIntervalMs = 1000;
    public const int MaxAudioWindows = 3;

    public static int Ahead(PlaybackSnapshot state, bool remote)
    {
        if (state.Paused) return PausedAhead;
        // Used only for sources without a shared range buffer.
        if (remote && !state.Cache.Eof && (state.Cache.Bytes > 0 || state.Cache.BytesPerSecond > 0) &&
            state.Cache.Seconds < 4 * state.Speed) return 1;
        return MaxAhead;
    }
}

// All clock and caption state stays on the player dispatcher. Native decoding,
// cache I/O and recognition run independently of the video event thread.
internal sealed class CaptionSession(PlaybackTrack audio, bool listen, Action<string> status,
    DiagnosticLog? log = null, long? loadId = null, int? edition = null)
{
    private const int Window = CaptionCache.WindowSeconds;
    private const int MaxReadAttempts = 3;
    private readonly CaptionTimeline _timeline = new();
    private CaptionCache? _cache;
    private CancellationTokenSource? _pending;
    private int _reading = -1, _ahead = CaptionPrefetch.PausedAhead;
    private bool _remote, _shared, _readingAudio, _seeking;
    private int _readFailures, _deferredWindow = -1;
    private float[]? _audioBlock;
    private double _blockStart;
    private long _resumeAfter, _retryAfter;
    private double _position, _duration;
    private int Current => (int)(Math.Max(0, _position) / Window);
    private bool _waiting = true;
    private string? _recent;
    private long _expires;
    public bool Listen => listen;
    private double _bufferedUntil;
    private int _bufferMisses;
    private long _missingOffset = -1, _lastGrowth, _firstMiss;
    private double _failedThrough;
    public string? Translated { get; private set; }

    public bool Matches(PlaybackTrack track) => track.Id == audio.Id && track.External == audio.External &&
        track.FfmpegIndex == audio.FfmpegIndex && track.Codec == audio.Codec;

    public string? Update(PlaybackSnapshot state, bool seeking, double delay, CaptionTranslation? translation = null)
    {
        Translated = null;
        bool jumped = (listen || _duration > 0) && Math.Abs(state.Position - delay - _position) > 3;
        _duration = state.Duration;
        _position = state.Position - delay;
        _waiting = seeking || !state.Started || state.Buffering;
        if (listen)
        {
            _waiting |= state.Paused || state.Muted || state.Volume <= 0;
            if (_waiting || jumped)
            {
                _pending?.Cancel();
                _recent = null;
                status(state.Muted || state.Volume <= 0 ? "播放器已静音，恢复音量后继续识别" : "等待播放声音…");
            }
            string? text = Environment.TickCount64 < _expires ? _recent : null;
            translation?.Listen(text);
            if (text != null) Translated = translation?.LiveText;
            return text;
        }

        double horizon = state.Cache.BufferedUntil(state.Position, state.Duration) ?? 0;
        if (Math.Abs(horizon - _bufferedUntil) > .001) _lastGrowth = Environment.TickCount64;
        _bufferedUntil = horizon;
        _ahead = _shared ? Math.Max(0, (int)Math.Ceiling(horizon / Window) - 1 - Current)
            : CaptionPrefetch.Ahead(state, _remote);
        // Recheck the destination when seeking ends, even for a short jump
        // across a boundary. Don't kill a slow inference on an ordinary tick.
        if (seeking || _seeking || jumped)
        {
            if (_reading != Current || _shared)
            {
                _pending?.Cancel();
                _audioBlock = null;
                ResetReadFailures();
            }
            translation?.Pause();
            _resumeAfter = Environment.TickCount64 + (_remote ? 650 : 180);
        }
        _seeking = seeking;
        if (state.Buffering && _readingAudio && _reading > Current)
        {
            _pending?.Cancel();
            _resumeAfter = Environment.TickCount64 + CaptionPrefetch.BackgroundIntervalMs;
        }
        _waiting |= Environment.TickCount64 < _resumeAfter;
        if (seeking) return null;
        var line = _timeline.LineAt(_position);
        if (translation != null)
        {
            if (!_waiting) translation.Update(Current, _timeline.WindowAt, _cache, _ahead,
                (int)Math.Clamp(_position * 1000, 0, int.MaxValue), _shared ? _bufferedUntil : double.PositiveInfinity);
            Translated = translation.Lookup(line);
        }
        return line?.Text;
    }

    internal static SpeechLine[] Clip(SpeechLine[] lines, double offset, double from, double to) =>
        lines.Select(c => c with { Start = Math.Max(from, c.Start + offset), End = Math.Min(to, c.End + offset) })
             .Where(c => c.End - c.Start >= .08 && !string.IsNullOrWhiteSpace(c.Text)).ToArray();

    public async Task RunAsync(string address, CaptionRecognizer recognizer, CaptionCache? cache, CancellationToken ct,
        MediaSession? media = null)
    {
        if (listen)
        {
            await ListenAsync(recognizer, ct);
            return;
        }
        _cache = cache;
        _remote = media?.IsRemote ?? FileLibrary.IsStream(address);
        _shared = media?.HasPlaybackStore == true;
        long backgroundAfter = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int current = Current;
            int next = current;
            double horizon = _shared ? Math.Min(_bufferedUntil, _duration) : _duration;
            while (next <= current + _ahead && _timeline.Covers(next, Math.Max(next * Window, _position),
                Math.Min((next + 1) * Window, horizon))) next++;
            double start = next * Window, end = Math.Min(start + Window, horizon);
            double from = _timeline.ContinueAt(next, Math.Max(start, _position), start);
            // Coalesce a growing tail. When playback is paused the last partial
            // window is still recognized, without waiting for a full 12 seconds.
            bool growing = end < Math.Min(start + Window, _duration) && end - from < 4 &&
                Environment.TickCount64 - _lastGrowth < 850;
            double required = Math.Max(from, _position);
            bool prepared = end > required && media?.AudioBuffer?.Covers(audio, required, end - required, edition) == true;
            bool hole = !prepared && next == _deferredWindow && next > current && (_missingOffset < 0 ||
                horizon <= _failedThrough + .5 && media?.Buffer?.Contains(_missingOffset) != true);
            if (_waiting || next > current + _ahead || end <= Math.Max(from, _position) + .001 || growing ||
                Environment.TickCount64 < _retryAfter || hole ||
                !prepared && next > current + (_remote ? 0 : CaptionPrefetch.PausedAhead) && Environment.TickCount64 < backgroundAfter)
            {
                await Task.Delay(200, ct);
                continue;
            }

            using var pending = _pending = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var token = pending.Token;
            _reading = next;
            try
            {
                if (current == next) status($"正在识别 {Format.Time(start)} 附近的对白…");
                var lines = cache == null ? null : await cache.ReadAsync(next, token);
                bool cached = lines != null;
                double first = start;
                if (lines == null)
                {
                    if (_waiting || next < Current || next > Current + _ahead) continue;
                    double offset = Math.Max(0, from - 2);
                    double stop = Math.Min(end + 2, horizon);
                    if (_shared)
                    {
                        // Prefer a complete speech window without its optional
                        // overlap to a second decode of already-evicted packets.
                        if (prepared && media?.AudioBuffer is { } pcm)
                        {
                            if (!pcm.Covers(audio, offset, end - offset, edition)) offset = required;
                            if (!pcm.Covers(audio, offset, stop - offset, edition)) stop = end;
                        }
                        else if (next == Current && _bufferMisses > 0) offset = Math.Max(from, _position);
                        if (end > _bufferedUntil + .001 || end <= offset + .001) continue;
                    }
                    var samples = await SamplesAsync(media, address, offset, stop, token);
                    token.ThrowIfCancellationRequested();
                    if (samples == null) continue; // Never cache a failed read as silence.
                    var segments = samples.Length < 1600 ? [] : await recognizer.DecodeAsync(samples, token);
                    lines = Clip(segments, offset, from, end);
                    first = Math.Max(offset, start);
                    if (from > start && offset <= from && _timeline.WindowAt(next) is { } prefix)
                    {
                        first = _timeline.StartAt(next);
                        lines = [.. prefix, .. lines];
                    }
                    backgroundAfter = Environment.TickCount64 + CaptionPrefetch.BackgroundIntervalMs;
                    if (cache != null && first <= start && end >= Math.Min(start + Window, _duration))
                        await cache.WriteAsync(next, lines, token);
                }
                else end = Math.Min(start + Window, _duration);
                token.ThrowIfCancellationRequested();
                _timeline.Store(next, lines, Current, first, end, _ahead);
                log?.Write(DiagnosticEvent.SpeechRecognized, loadId, audio.Id, audio.FfmpegIndex, first, end - first, lines.Length);
                string source = cached ? "本地缓存" : recognizer.Backend;
                double ready = Math.Min(end, horizon);
                status(Format.Join(source, next < Current ? "识别落后，可改用较小的模型" : $"已识别至 {Format.Time(ready)}"));
            }
            catch (Exception e) when (token.IsCancellationRequested && !ct.IsCancellationRequested && e is not OutOfMemoryException)
            {
                // Only this read was superseded by a seek or playback buffering.
                log?.Write(DiagnosticEvent.SpeechReadCanceled, loadId, audio.Id, audio.FfmpegIndex, start, end - start);
            }
            finally { _reading = -1; _pending = null; }
        }
    }

    // Keep first dialogue and retries small. For background network reads, reuse
    // one bounded PCM block instead of opening the video for each 12-second segment.
    // Never fetch over a possible disk-cache hit or beyond the current look-ahead.
    private async Task<float[]?> SamplesAsync(MediaSession? media, string address, double start,
        double end, CancellationToken token)
    {
        int wanted = (int)Math.Round((end - start) * CaptionAudio.SampleRate);
        int offset = (int)Math.Round((start - _blockStart) * CaptionAudio.SampleRate);
        if (_audioBlock is { } block && offset >= 0 && offset <= block.Length - wanted)
        {
            if (offset + wanted == block.Length) _audioBlock = null;
            return block.AsSpan(offset, wanted).ToArray();
        }
        _audioBlock = null;
        int extra = 0;
        if (_remote && media?.AudioBuffer == null && _cache == null && _reading > Current &&
            _readFailures == 0 && _deferredWindow != _reading)
        {
            while (extra + 1 < CaptionPrefetch.MaxAudioWindows && _reading + extra < Current + _ahead &&
                !_timeline.Has(_reading + extra + 1) &&
                (media?.HasPlaybackStore != true || _bufferedUntil >= end + (extra + 1) * Window)) extra++;
        }
        double length = Math.Min(_shared ? Math.Min(_duration, _bufferedUntil) : _duration, end + extra * Window) - start;
        var samples = await ReadAudioAsync(media, address, start, length, token);
        token.ThrowIfCancellationRequested();
        if (samples == null || samples.Length <= wanted) return samples;
        _blockStart = start;
        _audioBlock = samples;
        return samples.AsSpan(0, wanted).ToArray();
    }

    private void ResetReadFailures()
    {
        _readFailures = _bufferMisses = 0;
        _firstMiss = 0;
        _deferredWindow = -1;
        _missingOffset = -1;
        _retryAfter = 0;
    }

    private async Task<float[]?> ReadAudioAsync(MediaSession? media, string address, double offset, double length,
        CancellationToken token)
    {
        long started = Environment.TickCount64;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        _readingAudio = true;
        try
        {
            var samples = media != null
                ? await media.ReadAudioWindowAsync(audio, offset, length, deadline.Token, _duration, edition)
                : await CaptionAudio.ReadAsync(address, audio.Id, audio.FfmpegIndex, offset, length, deadline.Token, _duration, edition: edition);
            token.ThrowIfCancellationRequested();
            if (media?.HasPlaybackStore == true)
                log?.Write(DiagnosticEvent.SpeechBufferRead, loadId, audio.Id, audio.FfmpegIndex, offset, length,
                    count: samples.Length, elapsedMs: Environment.TickCount64 - started);
            ResetReadFailures();
            return samples;
        }
        catch (PlaybackBufferMissException e) when (!token.IsCancellationRequested)
        {
            // No upstream read or network retry here. The primary demuxer can still be filling a hole.
            _retryAfter = Environment.TickCount64 + 650;
            if (_reading > Current)
            {
                _deferredWindow = _reading;
                _missingOffset = e.Offset;
                _failedThrough = _bufferedUntil;
                return null;
            }
            if (_firstMiss == 0) _firstMiss = Environment.TickCount64;
            if (_bufferedUntil > _failedThrough + .5 && Environment.TickCount64 - _firstMiss < 15_000)
                _bufferMisses = 0;
            _failedThrough = _bufferedUntil;
            log?.Write(DiagnosticEvent.SpeechBufferWait, loadId, audio.Id, audio.FfmpegIndex, offset, length,
                count: ++_bufferMisses, elapsedMs: Environment.TickCount64 - started, code: (e.InnerException as MpvException)?.ErrorCode);
            if (_bufferMisses >= 8)
                throw new InvalidDataException("当前播放缓存不足以定位音轨，请改用直接识别播放声音。", e);
            status("正在等待播放缓存中的音频…");
            return null;
        }
        catch (Exception e) when (!token.IsCancellationRequested && e is not OutOfMemoryException)
        {
            var failure = deadline.IsCancellationRequested || e is OperationCanceledException
                ? new TimeoutException("读取音轨超时。", e) : e;
            // Count consecutive failed reads, even across ordinary window boundaries.
            // A slow broken source must not gain a fresh retry budget every 12s.
            int attempt = ++_readFailures;
            log?.Write(DiagnosticEvent.SpeechReadFailed, loadId, audio.Id, audio.FfmpegIndex, offset, length,
                count: attempt, elapsedMs: Environment.TickCount64 - started,
                error: failure, code: (e as MpvException)?.ErrorCode);

            if (failure is not (TimeoutException or HttpRequestException or IOException or
                MpvException { ErrorCode: -1 or -13 or -14 or -16 or -17 }) ||
                failure is FileNotFoundException or DirectoryNotFoundException) throw;
            if (attempt >= MaxReadAttempts)
                throw new InvalidDataException("连续读取音轨失败，请稍后重试或切换到「直接识别播放声音」。", failure);

            // Reserve the last attempt for the playhead. While waiting, the
            // dispatcher can still process a seek, a stop or a track change.
            _retryAfter = Environment.TickCount64 + (attempt == 1 ? 500 : 1500);
            if (_reading > Current && attempt == MaxReadAttempts - 1)
            {
                _deferredWindow = _reading;
                status("后续音频预读失败，播放到该段时重试。");
            }
            else status($"音轨读取中断，准备重试（{attempt}/{MaxReadAttempts - 1}）…");
            return null;
        }
        finally { _readingAudio = false; }
    }

    internal async Task ListenAsync(CaptionRecognizer recognizer, CancellationToken ct,
        Func<Action<float[]>, CancellationToken, Task>? source = null)
    {
        source ??= CaptionLoopback.CaptureAsync;
        while (true)
        {
            while (_waiting) await Task.Delay(150, ct);
            using var pending = _pending = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var token = pending.Token;
            var blocks = Channel.CreateBounded<float[]>(new BoundedChannelOptions(1)
            {
                SingleReader = true,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.DropOldest
            });
            status("正在听取播放器声音…");
            var buffer = new SpeechBuffer();
            var capture = source(data => buffer.Append(data, block => blocks.Writer.TryWrite(block)), token);
            try
            {
                while (true)
                {
                    var available = blocks.Reader.ReadAsync(token).AsTask();
                    if (await Task.WhenAny(available, capture) == capture)
                    {
                        await capture;
                        throw new InvalidDataException("播放器音频已停止。");
                    }
                    var lines = await recognizer.DecodeAsync(await available, token);
                    token.ThrowIfCancellationRequested();
                    string text = string.Join(" ", lines.Where(l => l.End > SpeechBuffer.OverlapSeconds).Select(l => l.Text));
                    if (text.Length != 0)
                    {
                        _recent = text;
                        _expires = Environment.TickCount64 + 4500;
                    }
                    status(Format.Join(recognizer.Backend, "正在识别播放器声音"));
                }
            }
            catch (Exception) when (token.IsCancellationRequested) { ct.ThrowIfCancellationRequested(); }
            finally
            {
                _pending = null;
                pending.Cancel();
                try { await capture; }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            }
        }
    }
}

internal sealed class CaptionTimeline
{
    private sealed record Segment(SpeechLine[] Lines, double Start, double End);
    private readonly Dictionary<int, Segment> _windows = [];

    public bool Has(int index) => _windows.ContainsKey(index);
    public bool Covers(int index, double position, double end) => _windows.TryGetValue(index, out var segment) &&
        segment.Start <= position + .001 && segment.End >= end - .001;

    public double ContinueAt(int index, double position, double fallback) =>
        _windows.TryGetValue(index, out var segment) && segment.Start <= position + .001 ? segment.End : fallback;

    public void Store(int index, SpeechLine[] lines, int current, double start = 0,
        double end = double.PositiveInfinity, int ahead = 0)
    {
        _windows[index] = new(lines, start, end);
        int limit = Math.Max(CaptionPrefetch.Capacity, ahead + 2);
        while (_windows.Count > limit) _windows.Remove(_windows.Keys.MaxBy(k => Math.Abs(k - current)));
    }

    public double StartAt(int index) => _windows[index].Start;
    public SpeechLine[]? WindowAt(int index) => _windows.GetValueOrDefault(index)?.Lines;

    public SpeechLine? LineAt(double time)
    {
        if (time < 0 || !_windows.TryGetValue((int)(time / CaptionCache.WindowSeconds), out var segment)) return null;
        foreach (var line in segment.Lines)
            if (time >= line.Start && time < line.End) return line;
        return null;
    }
}

// Leave the previous half-second in the next buffer so a word crossing the cut
// has context. Under load, the channel keeps only the newest complete block.
internal sealed class SpeechBuffer
{
    public const double OverlapSeconds = .5;
    private const int Overlap = (int)(CaptionWorker.Rate * OverlapSeconds);
    private float[] _data = new float[CaptionWorker.Rate * 4];
    private int _used = Overlap;

    public void Append(ReadOnlySpan<float> samples, Action<float[]> publish)
    {
        while (!samples.IsEmpty)
        {
            int take = Math.Min(samples.Length, _data.Length - _used);
            samples[..take].CopyTo(_data.AsSpan(_used));
            samples = samples[take..];
            _used += take;
            if (_used != _data.Length) continue;
            var ready = _data;
            _data = new float[ready.Length];
            ready.AsSpan(^Overlap).CopyTo(_data);
            _used = Overlap;
            publish(ready);
        }
    }
}
