using LovisPlayer.Playback;

namespace LovisPlayer.Desktop.Services;

/// <summary>
/// Detach the selected text stream while its source pages are still present.
/// The player clock schedules work and owns the small timeline. Only the
/// read-only demuxer runs in the background. It never receives a media URL.
/// </summary>
internal sealed class BufferedSubtitles(DiagnosticLog log) : IDisposable
{
    private const int WindowMs = 90_000;
    private readonly record struct Section(int Start, int End, int WaitAt = -1, long Missing = -1,
        int Attempts = 0, long RetryAt = 0, long Written = 0)
    {
        internal bool Ready(PlaybackBytes bytes, int position, int boundary, long now, long lastGrowth)
        {
            if (WaitAt < 0 || End > boundary || now < RetryAt) return false;
            // A missing index probe need not be the page that stopped decoding.
            // Moving into a gap also changes the cluster needed for the retry.
            return Missing >= 0 && bytes.Contains(Missing) || bytes.DiskWrittenUntil > Written ||
                position >= Start + 1_000 || boundary - WaitAt >= 5_000 ||
                Attempts <= 2 && now - lastGrowth >= 750;
        }
    }

    // Sorted, non-overlapping sections. Adjacent successful reads collapse to one
    // interval. A hole must neither count as coverage nor stall later extraction.
    private readonly List<Section> _sections = [];
    private readonly Dictionary<(int, string), SubtitleCue> _lines = [];
    private (PlaybackBytes? Bytes, long Load, int Sid, int? Index, int? Edition) _source;
    private CancellationTokenSource? _job;
    private long _lastGrowth, _restart;
    private int _position, _boundary, _characters;
    private bool _disposed;

    internal int Revision { get; private set; }
    internal int CueCount => _lines.Count;
    internal int Hits { get; private set; }
    internal double ThroughSeconds
    {
        get
        {
            int through = _position;
            foreach (var segment in _sections)
            {
                if (segment.End <= through) continue;
                if (segment.WaitAt >= 0 || segment.Start > through) break;
                through = segment.End;
            }
            return Math.Min(through, _boundary) / 1000d;
        }
    }

    internal SubtitleCue[] Read(long loadId, PlaybackTrack track, int from, int to, int? edition = null)
    {
        if (_source.Bytes is not { Length: > 0 } || _source.Load != loadId || _source.Sid != track.Id ||
            _source.Index != track.FfmpegIndex || _source.Edition != edition) return [];
        var result = _lines.Values.Where(c => c.EndMs > from && c.StartMs < to).ToArray();
        if (result.Length != 0) Hits++;
        return result;
    }

    internal void Update(PlaybackBytes? bytes, PlaybackSnapshot state, PlaybackTrack? track)
    {
        if (_disposed) return;
        if (bytes is not { Length: > 0 } || track is not { External: false, Translated: false, Id: > 0 } ||
            !SubtitleCue.IsText(track.Codec) || !state.Seekable || !state.Started || !state.CanReadTimeline)
        {
            if (_source.Bytes != null) Clear();
            return;
        }

        var source = (bytes, state.LoadId, track.Id, track.FfmpegIndex, state.TimelineEdition);
        if (_source != source)
        {
            Clear();
            _source = source;
        }
        if (state.Seeking || state.RestartCount != _restart)
        {
            _job?.Cancel();
            _restart = state.RestartCount;
            _sections.RemoveAll(s => s.WaitAt >= 0);
            if (state.Seeking) return;
        }
        _position = Milliseconds(state.Position);
        int boundary = Milliseconds(state.Cache.BufferedUntil(state.Position, state.Duration) ?? 0);
        if (_boundary != boundary) _lastGrowth = Environment.TickCount64;
        _boundary = boundary;
        if (_job == null && _boundary > _position)
        {
            int start = _position, end = _boundary, index = 0;
            int attempts = 0;
            long now = Environment.TickCount64;
            for (; index < _sections.Count; index++)
            {
                var section = _sections[index];
                if (section.End <= start) continue;
                if (section.Start > start)
                {
                    end = Math.Min(section.Start, end);
                    break;
                }
                if (section.Ready(bytes, _position, _boundary, now, _lastGrowth))
                {
                    attempts = section.Attempts;
                    end = section.End;
                    break;
                }
                start = section.End;
            }

            // Coalesce moving edges. Once the queue settles (also on pause),
            // extract the final fraction, even when smaller than a second.
            int step = start - _position > 8_000 ? 12_000 : 3_000;
            if (end <= start || attempts == 0 && end - start < step && end == _boundary &&
                now - _lastGrowth < 700) return;
            end = (int)Math.Min(end, (long)start + WindowMs);
            _job = new();
            _ = ScanAsync(_job, bytes, state, track, index, start, end, attempts);
        }
    }

    private async Task ScanAsync(CancellationTokenSource job, PlaybackBytes bytes, PlaybackSnapshot state, PlaybackTrack track,
        int index, int start, int end, int attempts)
    {
        long load = state.LoadId;
        // The preceding packet can have an inferred end. Revisit only that small
        // overlap, and keep the original timestamp for cues crossing the edge.
        int from = attempts > 0 ? start : Math.Max(_position, start - 2_000);
        // Retry without the preceding cluster that may already have rolled
        // out. Give very short gaps enough audio clock to prove their end.
        int stop = attempts == 0 ? end : (int)Math.Min(_boundary, (long)end + 2_000);
        double offset = from / 1000d, seconds = (stop - from) / 1000d;
        long began = Environment.TickCount64;
        long written = bytes.DiskWrittenUntil;
        var token = job.Token;
        BufferedSubtitleWindow result = default;
        Exception? failure = null;
        try
        {
            result = await SubtitleReader.ReadBufferedWindowAsync(bytes, track.Id, offset, seconds, token,
                track.FfmpegIndex, state.TimelineEdition, state.Duration);
        }
        catch (Exception error) { failure = error; }
        finally
        {
            _job = null;
            job.Dispose();
        }

        // Resume on the player dispatcher. A seek, track switch or close cancels
        // this token before invalidating the saved section index, even on errors.
        if (token.IsCancellationRequested || _disposed || bytes.Length <= 0) return;
        int through = from;
        long missing = -1;
        if (failure == null)
        {
            Store(result.Cues);
            through = Math.Clamp(Milliseconds(result.ThroughSeconds), from, end);
            missing = result.MissingOffset;
            log.Write(DiagnosticEvent.SubtitleBufferRead, load, track.Id, track.FfmpegIndex,
                offset, (through - from) / 1000d, result.Cues.Length, elapsedMs: Environment.TickCount64 - began);
        }
        else
        {
            if (failure is PlaybackBufferMissException miss) missing = miss.Offset;
            log.Write(DiagnosticEvent.SubtitleBufferWait, load, track.Id, track.FfmpegIndex,
                offset, seconds, elapsedMs: Environment.TickCount64 - began, error: failure);
        }
        if (attempts > 0) _sections.RemoveAt(index);
        if (through < end)
        {
            int delay = 300 << Math.Min(attempts, 5);
            _sections.Insert(index, new(Math.Max(start, through), end, _boundary, missing,
                attempts + 1, Environment.TickCount64 + delay, written));
        }
        if (through <= from || through < start) return;
        // The overlap of a successful later scan can itself close a gap.
        // Credit only the interval the decoder actually traversed.
        start = from;
        while (index > 0)
        {
            var before = _sections[index - 1];
            if (before.End < start || before.WaitAt >= 0 && before.End == start) break;
            if (before.WaitAt >= 0 && before.Start < start)
            {
                _sections[index - 1] = before with { End = start };
                break;
            }
            if (before.WaitAt < 0)
            {
                start = Math.Min(start, before.Start);
                through = Math.Max(through, before.End);
            }
            _sections.RemoveAt(--index);
        }
        if (index < _sections.Count && _sections[index] is { WaitAt: < 0 } after && after.Start == through)
        {
            through = after.End;
            _sections.RemoveAt(index);
        }
        _sections.Insert(index, new(start, through));
    }

    private void Store(SubtitleCue[] cues)
    {
        foreach (var cue in cues)
        {
            var key = (cue.StartMs, cue.Text);
            if (_lines.TryGetValue(key, out var old))
            {
                if (old.EndMs == cue.EndMs) continue;
            }
            else
            {
                // Same limits as a full loaded text track, now applied across all segments.
                if (_lines.Count >= SubtitleCue.MaxCount || _characters + cue.Text.Length > 2_000_000) return;
                _characters += cue.Text.Length;
            }
            _lines[key] = cue;
            Revision++;
        }
    }

    private static int Milliseconds(double seconds) => (int)Math.Clamp(Math.Round(seconds * 1000), 0, int.MaxValue - 1);

    private void Clear()
    {
        _job?.Cancel();
        _source = default;
        _lines.Clear();
        _sections.Clear();
        _position = _boundary = _characters = Hits = 0;
        Revision++;
    }

    public void Dispose()
    {
        _disposed = true;
        Clear();
    }
}
