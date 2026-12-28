using System.Buffers;
using System.Runtime.InteropServices;
using LovisPlayer.Playback;

namespace LovisPlayer.Desktop.Services;

/// <summary>Separate the selected track while its packets are still available.
/// Only speech-ready mono PCM survives eviction of the original video bytes.</summary>
internal sealed class BufferedAudio(PlaybackBytes bytes, DiagnosticLog? log = null)
{
    private const int Rate = CaptionAudio.SampleRate;
    private const int Window = CaptionCache.WindowSeconds * Rate;
    private const int Context = 2 * Rate;
    private const int Batch = 3 * Window;
    private const long Capacity = (1L << 30) / sizeof(short);
    private volatile Track? _track;
    private Task _worker = Task.CompletedTask;
    private bool _stopped;
    private long _hits;

    internal long Hits => Interlocked.Read(ref _hits);
    internal long StoredBytes => _track?.Pcm.StoredBytes ?? 0;
    internal double ThroughSeconds => _track?.ThroughSeconds ?? 0;

    private static long Sample(double time) => (long)Math.Round(time * Rate);

    internal bool Covers(PlaybackTrack audio, double start, double duration, int? edition = null) =>
        duration > 0 && start >= 0 && bytes.Length > 0 && _track is { } track && track.Matches(audio, edition) &&
        track.Pcm.Through(Sample(start)) >= Sample(start + duration);

    // Called on the dispatcher. No decoder, disk or synchronization waits here.
    internal void Update(PlaybackSnapshot state)
    {
        if (_stopped) return;
        var track = _track;
        if (bytes.Length == 0)
        {
            // A changed ETag or resource length revokes this relay's data.
            _track = null;
            track?.Cancel();
            return;
        }
        if (!state.Started || state.Seeking)
        {
            track?.Pause();
            return;
        }
        var audio = state.Seekable && state.CanReadTimeline
            ? state.Tracks.FirstOrDefault(t => t is { Type: "audio", Selected: true, External: false, Id: > 0 }) : null;
        int? edition = state.TimelineEdition;
        // Edition changes can preserve both the load ID and the stream index.
        if (track != null && (audio == null || !track.Matches(audio, edition) || state.LoadId != track.LoadId))
        {
            track.Cancel();
            _track = track = null;
        }
        if (audio == null || state.Cache.BufferedUntil(state.Position, state.Duration) is not { } end ||
            end <= state.Position) return;
        if (track == null)
        {
            var current = _track = track = new Track(bytes, audio, state.LoadId, edition, log);
            var prior = _worker;
            _worker = Task.Run(async () =>
            {
                await prior;
                await current.RunAsync();
            });
        }
        track.SetGoal(state, end);
    }

    internal Task StopAsync()
    {
        _stopped = true;
        _track?.Cancel();
        _track = null;
        return _worker;
    }

    internal async Task<float[]> ReadAsync(PlaybackTrack audio, double start, double duration,
        CancellationToken ct, double mediaDuration = 0, int? edition = null)
    {
        ct.ThrowIfCancellationRequested();
        if (duration is >= (1d / Rate) and <= 120 && start >= 0 && _track is { } track && track.Matches(audio, edition))
        {
            // Let a pending extraction of the same interval finish. Never queue
            // recognition behind a long scan or block the player dispatcher.
            if (track.InFlight(start, duration) is { } pending)
                await pending.WaitAsync(ct).ConfigureAwait(false);
            long first = Sample(start);
            var cached = await Task.Run(() => track.Pcm.Read(first, (int)(Sample(start + duration) - first)), ct)
                .ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (cached != null && _track == track && bytes.Length > 0)
            {
                Interlocked.Increment(ref _hits);
                return cached;
            }
        }
        // A miss (or unavailable temp storage) still has no URL to reopen.
        return await CaptionAudio.ReadAsync("", audio.Id, audio.FfmpegIndex, start, duration, ct, mediaDuration, bytes, edition)
            .ConfigureAwait(false);
    }

    private sealed record Goal(long Position, long End, double Duration, long Restart, long Changed);
    private sealed record Pending(long Start, long End, CancellationTokenSource Deadline)
    {
        internal TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Track(PlaybackBytes source, PlaybackTrack audio, long loadId, int? edition, DiagnosticLog? log)
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly SemaphoreSlim _wake = new(0, 1);
        private readonly Lock _seek = new();
        private volatile Goal? _goal;
        private volatile Pending? _pending;
        internal long LoadId => loadId;
        internal PcmFile Pcm { get; } = new();
        internal double ThroughSeconds
        {
            get
            {
                if (_goal is not { } goal) return 0;
                long end = Pcm.Through(goal.Position);
                return end > goal.Position ? Math.Min(goal.End, end) / (double)Rate : 0;
            }
        }

        internal bool Matches(PlaybackTrack other, int? otherEdition) => otherEdition == edition && !other.External && other.Id == audio.Id &&
            other.FfmpegIndex == audio.FfmpegIndex && other.Codec == audio.Codec;

        internal void Cancel() => _stop.Cancel();
        internal void Pause()
        {
            if (_goal == null) return;
            _goal = null;
            lock (_seek) _pending?.Deadline.Cancel();
        }
        internal Task? InFlight(double start, double duration) =>
            _pending is { } pending && Sample(start + duration) > pending.Start && Sample(start) < pending.End
                ? pending.Ready.Task : null;

        internal void SetGoal(PlaybackSnapshot state, double end)
        {
            long stop = Sample(end);
            var old = _goal;
            long position = Math.Max(0, Sample(state.Position));
            if (old != null && old.End == stop && old.Position == position && old.Restart == state.RestartCount) return;
            if (old != null && old.Restart != state.RestartCount) Pause();
            long changed = old != null && old.End == stop ? old.Changed : Environment.TickCount64;
            _goal = new(position, stop, state.Duration, state.RestartCount, changed);
            if (_wake.CurrentCount == 0) _wake.Release();
        }

        internal async Task RunAsync()
        {
            var ct = _stop.Token;
            long restart = -1, from = 0, nextProgress = 0, nextWarning = 0;
            var gaps = new List<(long Start, long End, long Missing)>();
            int failures = 0;
            try
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (_goal is not { } goal)
                    {
                        await _wake.WaitAsync(ct);
                        continue;
                    }
                    if (goal.Restart != restart)
                    {
                        restart = goal.Restart;
                        from = Math.Max(0, goal.Position / Window * Window - Context);
                        gaps.Clear();
                        failures = 0;
                    }
                    // Keep enough history for a complete current window and overlap
                    // without wrapping a very long spool over the active playhead.
                    from = Math.Max(from, goal.Position - Window - Context);
                    long cursor = Pcm.Through(from);
                    if (cursor < goal.Position && Pcm.Through(goal.Position) > goal.Position)
                    {
                        from = goal.Position;
                        cursor = Pcm.Through(from);
                    }
                    long limit = Math.Min(goal.End, from + Capacity - 2 * Batch);
                    // A seek or a track switch may need an evicted cluster.
                    // Keep preparing later windows. Never count a skipped
                    // interval as PCM, or repeatedly open a decoder for it.
                    for (int i = 0; i < gaps.Count && cursor < limit; i++)
                    {
                        var gap = gaps[i];
                        if (gap.End <= from || gap.Missing >= 0 && source.Contains(gap.Missing))
                        {
                            gaps.RemoveAt(i--);
                            continue;
                        }
                        if (gap.Start > cursor) limit = Math.Min(limit, gap.Start);
                        else if (gap.End > cursor) cursor = Pcm.Through(gap.End);
                    }
                    long length = Math.Min(failures > 0 ? Window : Batch, Pcm.NextGapEnd(cursor, limit) - cursor);
                    // Group fast-growing tails. A pause or a full queue always
                    // flushes the last partial interval, even below one second.
                    if (length <= 0)
                    {
                        if (gaps.Count == 0) await _wake.WaitAsync(ct);
                        else await _wake.WaitAsync(2000, ct);
                        continue;
                    }
                    if (cursor + length == goal.End && length < (cursor == from ? 4 * Rate : Window) &&
                        (cursor > goal.Position + Rate || length < Rate) &&
                        Environment.TickCount64 - goal.Changed < 450)
                    {
                        await Task.Delay(90, ct);
                        continue;
                    }
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var pending = new Pending(cursor, cursor + length, deadline);
                    lock (_seek)
                    {
                        if (_goal?.Restart != restart) continue;
                        _pending = pending;
                    }
                    long began = Environment.TickCount64;
                    int delay = 0;
                    try
                    {
                        deadline.CancelAfter(TimeSpan.FromSeconds(8));
                        var data = await CaptionAudio.ReadAsync("", audio.Id, audio.FfmpegIndex, cursor / (double)Rate,
                            length / (double)Rate, deadline.Token, goal.Duration, source, edition);
                        ct.ThrowIfCancellationRequested();
                        if (source.Length == 0) break;
                        if (data.Length == 0) throw new InvalidDataException("Empty audio window.");
                        try { Pcm.Append(cursor, data); }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
                        {
                            log?.Write(DiagnosticEvent.SpeechPrepareWait, loadId, audio.Id, audio.FfmpegIndex,
                                cursor / (double)Rate, error: error);
                            break; // No temp storage. The original in-memory read path remains available.
                        }
                        if (began >= nextProgress)
                        {
                            log?.Write(DiagnosticEvent.SpeechPrepared, loadId, audio.Id, audio.FfmpegIndex,
                                cursor / (double)Rate, data.Length / (double)Rate, data.Length,
                                elapsedMs: Environment.TickCount64 - began);
                            nextProgress = began + 30_000;
                        }
                        failures = 0;
                    }
                    catch (Exception error) when (error is IOException or MpvException or InvalidDataException or
                        TimeoutException or OperationCanceledException or UnauthorizedAccessException)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (_goal?.Restart != restart) continue;
                        if (began >= nextWarning)
                        {
                            log?.Write(DiagnosticEvent.SpeechPrepareWait, loadId, audio.Id, audio.FfmpegIndex,
                                cursor / (double)Rate, length / (double)Rate, elapsedMs: Environment.TickCount64 - began,
                                error: error, code: (error as MpvException)?.ErrorCode);
                            nextWarning = began + 30_000;
                        }
                        // A seek often starts at the nearest keyframe, without the
                        // previous speech window. Do not invent samples in that gap.
                        if (cursor < goal.Position && cursor == from && failures == 0)
                            from = goal.Position;
                        else if (failures >= 2)
                        {
                            var miss = (error as PlaybackBufferMissException)?.Offset ?? -1;
                            // A seek can start between two MKV clusters. Missing
                            // preroll for the first one says nothing about the
                            // rest of this 12-second window. Try the next second
                            // near the playhead, keeping the actual hole explicit.
                            long skip = miss >= 0 && cursor <= goal.Position + Rate
                                ? Math.Min(length, Rate) : length;
                            gaps.Add((cursor, cursor + skip, miss));
                            gaps.Sort((a, b) => a.Start.CompareTo(b.Start));
                            failures = 0;
                            continue;
                        }
                        delay = 100 << Math.Min(failures++, 4);
                    }
                    finally
                    {
                        lock (_seek) _pending = null;
                        pending.Ready.TrySetResult();
                    }
                    if (delay > 0) await Task.Delay(delay, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // A failed optional extractor must never fault player shutdown or
                // the next track's worker. Live decoding can still read the relay.
                if (!ct.IsCancellationRequested)
                    log?.Write(DiagnosticEvent.SpeechPrepareWait, loadId, audio.Id, audio.FfmpegIndex, error: error);
            }
            finally { Pcm.Dispose(); }
        }
    }

    // Append compact 16-bit speech data. File offsets are independent of the
    // media timeline: seeking to hour two doesn't allocate the preceding hours.
    private sealed class PcmFile : IDisposable
    {
        private readonly record struct SpanEntry(long Start, long End, long File)
        {
            public long FileEnd => File + End - Start;
        }

        private readonly Lock _io = new();
        private volatile SpanEntry[] _ranges = [];
        private FileStream? _file;
        private long _next;
        internal long StoredBytes => _ranges.Sum(r => r.End - r.Start) * sizeof(short);

        internal long Through(long sample)
        {
            foreach (var range in _ranges)
            {
                if (range.Start > sample) break;
                sample = Math.Max(sample, range.End);
            }
            return sample;
        }

        internal long NextGapEnd(long start, long end)
        {
            foreach (var range in _ranges)
                if (range.Start > start) return Math.Min(end, range.Start);
            return end;
        }

        internal void Append(long start, float[] data)
        {
            var packed = ArrayPool<short>.Shared.Rent(data.Length);
            try
            {
                for (int i = 0; i < data.Length; i++)
                    packed[i] = (short)Math.Clamp((int)MathF.Round(data[i] * 32768), short.MinValue, short.MaxValue);
                lock (_io)
                {
                    _file ??= new(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), FileMode.CreateNew,
                        FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose | FileOptions.RandomAccess);
                    if (_next + data.Length > Capacity) _next = 0;
                    RandomAccess.Write(_file.SafeFileHandle, MemoryMarshal.AsBytes(packed.AsSpan(0, data.Length)),
                        _next * sizeof(short));
                    var entry = new SpanEntry(start, start + data.Length, _next);
                    _next = entry.FileEnd;
                    var ranges = new List<SpanEntry>(_ranges.Length + 1);
                    foreach (var old in _ranges)
                    {
                        if (old.FileEnd <= entry.File || old.File >= entry.FileEnd)
                        {
                            if (old.End == entry.Start && old.FileEnd == entry.File)
                                entry = new(old.Start, entry.End, old.File);
                            else ranges.Add(old);
                            continue;
                        }
                        // Ring wrap: retain only samples not overwritten.
                        if (old.File < entry.File)
                            ranges.Add(old with { End = old.Start + entry.File - old.File });
                        if (old.FileEnd > entry.FileEnd)
                            ranges.Add(old with { Start = old.Start + entry.FileEnd - old.File, File = entry.FileEnd });
                    }
                    ranges.Add(entry);
                    _ranges = [.. ranges.OrderBy(r => r.Start)];
                }
            }
            finally { ArrayPool<short>.Shared.Return(packed, clearArray: true); }
        }

        internal float[]? Read(long start, int count)
        {
            lock (_io)
            {
                if (_file == null || Through(start) < start + count) return null;
                var data = new float[count];
                var scratch = ArrayPool<short>.Shared.Rent(count);
                try
                {
                    int used = 0;
                    foreach (var range in _ranges)
                    {
                        if (range.End <= start) continue;
                        int take = (int)Math.Min(range.End - start, count - used);
                        long offset = (range.File + start - range.Start) * sizeof(short);
                        var target = MemoryMarshal.AsBytes(scratch.AsSpan(used, take));
                        while (!target.IsEmpty)
                        {
                            int read = RandomAccess.Read(_file.SafeFileHandle, target, offset);
                            if (read <= 0) return null;
                            target = target[read..];
                            offset += read;
                        }
                        start += take;
                        used += take;
                        if (used == count) break;
                    }
                    for (int i = 0; i < count; i++) data[i] = scratch[i] / 32768f;
                    return data;
                }
                catch (IOException) { return null; }
                finally { ArrayPool<short>.Shared.Return(scratch, clearArray: true); }
            }
        }

        public void Dispose()
        {
            lock (_io)
            {
                _ranges = [];
                _file?.Dispose();
                _file = null;
            }
        }
    }
}
