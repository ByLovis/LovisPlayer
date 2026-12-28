using System.Threading.Channels;
using LovisPlayer.Playback;

namespace LovisPlayer.Desktop.Services;

// All clock and caption state stays on the player dispatcher. Native decoding,
// cache I/O and recognition run independently of the video event thread.
internal sealed class CaptionSession(PlaybackTrack audio, bool listen, Action<string> status)
{
    private const int Window = CaptionCache.WindowSeconds;
    private readonly CaptionTimeline _timeline = new();
    private CaptionCache? _cache;
    private CancellationTokenSource? _pending;
    private int _reading = -1;
    private double _position, _duration;
    private int Current => (int)(Math.Max(0, _position) / Window);
    private bool _waiting = true;
    private string? _recent;
    private long _expires;
    public bool Listen => listen;
    public string? Translated { get; private set; }

    public bool Matches(PlaybackTrack track) => track.Id == audio.Id && track.External == audio.External &&
        track.FfmpegIndex == audio.FfmpegIndex && track.Codec == audio.Codec;

    public string? Update(PlaybackSnapshot state, bool seeking, double delay, CaptionTranslation? translation = null)
    {
        Translated = null;
        _duration = state.Duration;
        bool jumped = Math.Abs(state.Position - delay - _position) > 3;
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

        // A slow first inference may cross a window boundary. Killing the
        // process on ordinary playback would cause repeated cold starts.
        if (_reading >= 0 && (seeking || jumped) && (_reading < Current || _reading > Current + 2 ||
            _reading > Current && !_timeline.Has(Current))) _pending?.Cancel();
        if (seeking)
        {
            translation?.Pause();
            return null;
        }
        var line = _timeline.LineAt(_position);
        if (translation != null)
        {
            if (!_waiting) translation.Update(Current, _timeline.WindowAt, _cache);
            Translated = translation.Lookup(line);
        }
        return line?.Text;
    }

    internal static SpeechLine[] Clip(SpeechLine[] lines, double offset, double from, double to) =>
        lines.Select(c => c with { Start = Math.Max(from, c.Start + offset), End = Math.Min(to, c.End + offset) })
             .Where(c => c.End - c.Start >= .08 && !string.IsNullOrWhiteSpace(c.Text)).ToArray();

    public async Task RunAsync(string address, CaptionRecognizer recognizer, CaptionCache? cache, CancellationToken ct)
    {
        if (listen)
        {
            await ListenAsync(recognizer, ct);
            return;
        }
        _cache = cache;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int current = Current;
            int next = current;
            while (_timeline.Has(next)) next++;
            if (_waiting || next > current + 2 || next * Window >= _duration - .001)
            {
                await Task.Delay(200, ct);
                continue;
            }

            using var pending = _pending = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var token = pending.Token;
            _reading = next;
            try
            {
                double start = next * Window, end = Math.Min(start + Window, _duration);
                if (current == next) status($"正在识别 {Format.Time(start)} 附近的对白…");
                var lines = cache == null ? null : await cache.ReadAsync(next, token);
                bool cached = lines != null;
                if (lines == null)
                {
                    // A little context on either side avoids cutting words at exact window boundaries.
                    double offset = Math.Max(0, start - 2);
                    var samples = await CaptionAudio.ReadAsync(address, audio.Id, audio.FfmpegIndex, offset,
                        Math.Min(end + 2, _duration) - offset, token);
                    var segments = samples.Length < 1600 ? [] : await recognizer.DecodeAsync(samples, token);
                    lines = Clip(segments, offset, start, end);
                    if (cache != null) await cache.WriteAsync(next, lines, token);
                }
                token.ThrowIfCancellationRequested();
                _timeline.Store(next, lines, Current);
                string source = cached ? "本地缓存" : recognizer.Backend;
                status(Format.Join(source, next < Current ? "识别落后，可改用较小的模型" : $"已识别至 {Format.Time(end)}"));
            }
            catch (Exception) when (token.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                // Only this window was superseded by a seek.
            }
            finally { _reading = -1; _pending = null; }
        }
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
        if (_windows.Count > 80) _windows.Remove(_windows.Keys.MaxBy(k => Math.Abs(k - current)));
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
