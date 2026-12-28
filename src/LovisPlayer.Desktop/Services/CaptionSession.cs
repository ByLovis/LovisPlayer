using System.Threading.Channels;
using LovisPlayer.Playback;

namespace LovisPlayer.Desktop.Services;

// The budget includes the current 12-second segment. Only one short block of
// audio is shared across adjacent reads. Paid requests are not queued ahead.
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
        // Keep the audible player ahead of a second network reader when the
        // demuxer has less than four seconds of playback in reserve.
        if (remote && !state.Cache.Eof && (state.Cache.Bytes > 0 || state.Cache.BytesPerSecond > 0) &&
            state.Cache.Seconds < 4 * state.Speed) return 1;
        return MaxAhead;
    }
}

// All clock and caption state stays on the player dispatcher. Native decoding,
// cache I/O and recognition run independently of the video event thread.
internal sealed class CaptionSession(PlaybackTrack audio, bool listen, Action<string> status,
    DiagnosticLog? log = null, long? loadId = null)
{
    private const int Window = CaptionCache.WindowSeconds;
    private const int MaxReadAttempts = 3;
    private readonly CaptionTimeline _timeline = new();
    private CaptionCache? _cache;
    private CancellationTokenSource? _pending;
    private int _reading = -1, _ahead = CaptionPrefetch.PausedAhead;
    private bool _remote, _readingAudio, _seeking;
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
    private int? _denied;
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

        _ahead = CaptionPrefetch.Ahead(state, _remote);
        // Recheck the destination when seeking ends, even for a short jump
        // across a boundary. Don't kill a slow inference on an ordinary tick.
        if (seeking || _seeking || jumped)
        {
            if (_reading != Current)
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
                (int)Math.Clamp(_position * 1000, 0, int.MaxValue));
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
        long backgroundAfter = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int current = Current;
            if (_denied.HasValue)
            {
                // A refusal on speculative work must not throw away already recognized dialogue.
                if (!_waiting && !_timeline.Has(current))
                    throw new InvalidDataException($"服务器拒绝额外音轨请求（HTTP {_denied}），可切换到「直接识别播放声音」。");
                await Task.Delay(200, ct);
                continue;
            }
            int next = current;
            while (next <= current + _ahead && _timeline.Has(next)) next++;
            if (_waiting || next > current + _ahead || next * Window >= _duration - .001 ||
                Environment.TickCount64 < _retryAfter || next == _deferredWindow && next > current ||
                next > current + (_remote ? 0 : CaptionPrefetch.PausedAhead) && Environment.TickCount64 < backgroundAfter)
            {
                await Task.Delay(200, ct);
                continue;
            }

            using var pending = _pending = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var token = pending.Token;
            _reading = next;
            double start = next * Window, end = Math.Min(start + Window, _duration);
            try
            {
                if (current == next) status($"正在识别 {Format.Time(start)} 附近的对白…");
                var lines = cache == null ? null : await cache.ReadAsync(next, token);
                bool cached = lines != null;
                if (lines == null)
                {
                    // The playback budget can change during an asynchronous cache lookup.
                    if (_waiting || next < Current || next > Current + _ahead) continue;
                    // A little context on either side avoids cutting words at exact window boundaries.
                    double offset = Math.Max(0, start - 2);
                    var samples = await SamplesAsync(media, address, offset, Math.Min(end + 2, _duration), token);
                    token.ThrowIfCancellationRequested();
                    if (samples == null) continue; // Failed reads must never be cached as silence.
                    var segments = samples.Length < 1600 ? [] : await recognizer.DecodeAsync(samples, token);
                    lines = Clip(segments, offset, start, end);
                    backgroundAfter = Environment.TickCount64 + CaptionPrefetch.BackgroundIntervalMs;
                    if (cache != null) await cache.WriteAsync(next, lines, token);
                }
                token.ThrowIfCancellationRequested();
                _timeline.Store(next, lines, Current);
                log?.Write(DiagnosticEvent.SpeechRecognized, loadId, audio.Id, audio.FfmpegIndex, start, end - start, lines.Length);
                string source = cached ? "本地缓存" : recognizer.Backend;
                status(Format.Join(source, next < Current ? "识别落后，可改用较小的模型" : $"已识别至 {Format.Time(end)}"));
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
        if (_remote && _cache == null && _reading > Current && _readFailures == 0)
        {
            while (extra + 1 < CaptionPrefetch.MaxAudioWindows && _reading + extra < Current + _ahead &&
                !_timeline.Has(_reading + extra + 1)) extra++;
        }
        double length = Math.Min(_duration, end + extra * Window) - start;
        var samples = await ReadAudioAsync(media, address, start, length, token);
        token.ThrowIfCancellationRequested();
        if (samples == null || samples.Length <= wanted) return samples;
        _blockStart = start;
        _audioBlock = samples;
        return samples.AsSpan(0, wanted).ToArray();
    }

    private void ResetReadFailures()
    {
        _readFailures = 0;
        _deferredWindow = -1;
        _retryAfter = 0;
    }

    private async Task<float[]?> ReadAudioAsync(MediaSession? media, string address, double offset, double length,
        CancellationToken token)
    {
        var response = new RelayResponseInfo();
        long started = Environment.TickCount64;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        _readingAudio = true;
        try
        {
            var samples = media != null
                ? await media.ReadAudioWindowAsync(audio, offset, length, response, deadline.Token, _duration)
                : await CaptionAudio.ReadAsync(address, audio.Id, audio.FfmpegIndex, offset, length, deadline.Token, _duration);
            token.ThrowIfCancellationRequested();
            ResetReadFailures();
            return samples;
        }
        catch (Exception e) when (!token.IsCancellationRequested && e is not OutOfMemoryException)
        {
            int? http = response.Status ?? (int?)(e as HttpRequestException)?.StatusCode;
            var failure = deadline.IsCancellationRequested || e is OperationCanceledException
                ? new TimeoutException("读取音轨超时。", e) : e;
            // Count consecutive failed reads, even across ordinary window boundaries.
            // A slow broken source must not gain a fresh retry budget every 12s.
            int attempt = ++_readFailures;
            log?.Write(DiagnosticEvent.SpeechReadFailed, loadId, audio.Id, audio.FfmpegIndex, offset, length,
                count: attempt, status: http, elapsedMs: Environment.TickCount64 - started,
                error: failure, code: (e as MpvException)?.ErrorCode);

            if (http is >= 400 and < 500 and not (408 or 429))
            {
                _denied = http;
                if (_reading > Current) status($"后续音轨不可用（HTTP {http}），继续显示已识别的字幕。");
                return null;
            }
            if (failure is not (TimeoutException or HttpRequestException or IOException or
                MpvException { ErrorCode: -1 or -13 or -14 or -16 or -17 }) ||
                failure is FileNotFoundException or DirectoryNotFoundException) throw;
            if (attempt >= MaxReadAttempts)
            {
                string detail = http is >= 400 ? $"（HTTP {http}）" : "";
                throw new InvalidDataException($"连续读取音轨失败{detail}，请稍后重试或切换到「直接识别播放声音」。", failure);
            }

            // Reserve the last attempt for the playhead. While waiting, the
            // dispatcher can still process a seek, a stop or a track change.
            _retryAfter = Environment.TickCount64 + (http == 429 ? 3000 : attempt == 1 ? 500 : 1500);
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
    private readonly Dictionary<int, SpeechLine[]> _windows = [];

    public bool Has(int index) => _windows.ContainsKey(index);

    public void Store(int index, SpeechLine[] lines, int current)
    {
        _windows[index] = lines;
        if (_windows.Count > CaptionPrefetch.Capacity) _windows.Remove(_windows.Keys.MaxBy(k => Math.Abs(k - current)));
    }

    public SpeechLine[]? WindowAt(int index) => _windows.GetValueOrDefault(index);

    public SpeechLine? LineAt(double time)
    {
        if (time < 0 || !_windows.TryGetValue((int)(time / CaptionCache.WindowSeconds), out var lines)) return null;
        foreach (var line in lines)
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
