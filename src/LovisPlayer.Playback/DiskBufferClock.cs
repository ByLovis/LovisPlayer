using System.Globalization;
using LovisPlayer.Core;
using Native = LovisPlayer.Playback.MpvNative;

namespace LovisPlayer.Playback;

/// <summary>
/// Translate the contiguous disk read-ahead into media time. A muted, unpaced
/// audio-only instance follows the cache through stream_cb. The worker never
/// receives the original URL and never estimates a time from file size.
/// </summary>
public sealed class DiskBufferClock(PlaybackBytes bytes)
{
    // A request can restart inside the same contiguous byte range. Only a
    // different representation, edition, track or disk generation invalidates it.
    private readonly record struct Source(long Load, long Generation, long Length, int Aid, int? Index, int? Edition);
    private Source _source;
    private Task _worker = Task.CompletedTask;
    private Probe? _probe;
    private long _lastWrite, _nextAttempt, _restart, _aheadSince;
    private double _from = double.PositiveInfinity, _through, _lastAttempt;
    private int _failures;
    private bool _stopped, _seeking;

    public double ThroughSeconds => _seeking ? 0 : _through;
    public int ProbeCount { get; private set; }
    public long MissingOffset { get; private set; } = -1;
    // Absolute, exclusive byte offset actually reached by the decoder, never
    // inferred from the writer's position when a worker happens to exit.
    public long LastEdge { get; private set; } = -1;

    // All state here belongs to the playback dispatcher. No waits, disk reads,
    // mpv calls or retries on this thread.
    public void Update(PlaybackSnapshot native)
    {
        if (_stopped) return;
        if (native.Seeking)
        {
            // Some track lists disappear during a seek. Keep the old probe
            // private until the next stable snapshot proves continuity.
            _seeking = true;
            return;
        }
        long length = bytes.Length;
        if (bytes.Disk is not { Available: true } disk || !native.Started || !native.Seekable ||
            !native.CanReadTimeline || length <= 0 || !double.IsFinite(native.Duration) || native.Duration <= 0)
        {
            Reset();
            return;
        }
        // No audio decoder or bitrate estimate is needed once every byte
        // from playback to EOF is available. Recheck this on every sample,
        // including after seeks within the same generation. Never carry the
        // shortcut into a new range as a decoded timestamp.
        if (disk.CoversRemainder(length, native.PacketOffset))
        {
            Reset();
            _through = native.Duration;
            return;
        }
        // An external soundtrack is not inside this file. A muted internal
        // track still gives us the container clock without changing playback.
        var track = native.Tracks.FirstOrDefault(t => t is { Type: "audio", Selected: true, External: false, Id: > 0 }) ??
            native.Tracks.FirstOrDefault(t => t is { Type: "audio", External: false, Id: > 0 });
        if (track == null)
        {
            Reset();
            return;
        }
        var source = new Source(native.LoadId, disk.Generation, length, track.Id, track.FfmpegIndex, native.TimelineEdition);
        double main = native.Cache.BufferedUntil(native.Position, native.Duration) ?? native.Position;
        if (source != _source || (_seeking || _restart != native.RestartCount) &&
            (main < _from || native.Position > Math.Max(_through, _probe?.Through ?? 0)))
        {
            Reset();
            _source = source;
        }
        _restart = native.RestartCount;
        _seeking = false;
        long written = bytes.DiskWrittenUntil;
        long now = Environment.TickCount64;
        if (written <= bytes.DiskReadUntil) _aheadSince = 0;
        else if (_aheadSince == 0) _aheadSince = now;
        if (_probe is { } current)
        {
            // A short producer/consumer tie at startup must not cancel a
            // connected decoder. Its stream callback already bounds the wait.
            bool finished = _worker.IsCompleted;
            _through = Math.Max(_through, current.Through);
            if (!finished) return;
            MissingOffset = current.Missing;
            _lastWrite = current.FinishedAt;
            if (current.Edge >= 0 && current.Through > current.Start)
            {
                LastEdge = Math.Max(LastEdge, current.Edge);
                _failures = 0;
                _nextAttempt = now + 200;
            }
            else
            {
                // A transient index/decoder failure can coincide with the
                // last write before pause. Retry twice even on a static file.
                _failures = Math.Min(3, _failures + 1);
                _nextAttempt = now + (1200 << (_failures - 1));
            }
            _probe = null;
        }
        if (!_worker.IsCompleted || _aheadSince == 0 || now < _nextAttempt ||
            written < source.Length && now - _aheadSince < 250) return;
        // On a static partial cache a failed seek into one damaged cluster
        // should not suppress probing forever once native playback moves on.
        bool movedPastFailure = _failures == 3 && main >= _lastAttempt + 15;
        if (written <= _lastWrite && _failures is not (1 or 2) && !movedPastFailure &&
            (MissingOffset < 0 || !bytes.Contains(MissingOffset))) return;
        double start = Math.Max(main, ThroughSeconds);
        if (start >= native.Duration) return;
        _from = Math.Min(_from, native.Position);
        _lastAttempt = start;
        var next = _probe = new Probe(bytes, source, start, native.Duration);
        ProbeCount++;
        _worker = Task.Run(next.Run);
    }

    private void Reset()
    {
        _probe?.Cancel();
        _probe = null;
        _source = default;
        _lastWrite = _nextAttempt = _aheadSince = 0;
        _failures = 0;
        _seeking = false;
        _from = double.PositiveInfinity;
        _through = _lastAttempt = 0;
        MissingOffset = LastEdge = -1;
    }

    public Task StopAsync()
    {
        _stopped = true;
        Reset();
        return _worker;
    }

    private sealed class Probe(PlaybackBytes bytes, Source source, double start, double duration)
    {
        private readonly CancellationTokenSource _stop = new();
        private long _lastEdge = -1;
        private double _through;
        internal double Through => Volatile.Read(ref _through);
        internal double Start => start;
        internal long Edge => Interlocked.Read(ref _lastEdge);
        internal long FinishedAt { get; private set; }
        internal long Missing { get; private set; } = -1;
        internal void Cancel()
        {
            lock (_stop)
            {
                if (!_stop.IsCancellationRequested) _stop.Cancel();
            }
        }

        private bool Current => !_stop.IsCancellationRequested && bytes.DiskActive &&
            bytes.Disk?.Generation == source.Generation && bytes.Length == source.Length;

        // A random probe for a container index must fail fast. Only wait on
        // the exact growing edge, briefly, on the auxiliary demuxer thread.
        private bool WaitForPage(long offset)
        {
            if (!Current) return false;
            if (offset != bytes.DiskWrittenUntil) return bytes.Contains(offset);
            for (int i = 0; i < 40 && Current; i++)
            {
                if (bytes.DiskWrittenUntil > offset) return true;
                if (_stop.Token.WaitHandle.WaitOne(25)) break;
            }
            Interlocked.Exchange(ref _lastEdge, offset);
            return false;
        }

        internal void Run()
        {
            if (!Current) return;
            var input = new Native.ReadOnlyStream(bytes, _stop.Token, WaitForPage);
            nint handle = 0;
            try
            {
                var options = PlaybackProfile.Startup(0);
                options["vid"] = options["sid"] = options["sub-auto"] = options["audio-file-auto"] = "no";
                options["access-references"] = options["ordered-chapters"] = options["cache-pause"] = "no";
                options["demuxer-lavf-o"] = "protocol_whitelist=lovispreview";
                options["stream-buffer-size"] = "64KiB";
                options["cache"] = "no";
                options["demuxer-readahead-secs"] = options["demuxer-max-back-bytes"] = "0";
                options["demuxer-max-bytes"] = "4MiB";
                options["ao-null-untimed"] = options["untimed"] = options["hr-seek"] = options["pause"] = "yes";
                options["keep-open"] = "always";
                options["aid"] = source.Aid.ToString(CultureInfo.InvariantCulture);
                if (source.Edition is int edition) options["edition"] = edition.ToString(CultureInfo.InvariantCulture);
                options["start"] = start.ToString("F6", CultureInfo.InvariantCulture);
                handle = Native.Create();
                if (handle == 0) return;
                foreach (var (name, value) in options) Native.Check(Native.Option(handle, name, value));
                Native.Check(Native.Initialize(handle));
                input.Open(handle);
                bool started = false;
                long deadline = Environment.TickCount64 + 8000;
                while (Current && Environment.TickCount64 < deadline)
                {
                    var evt = Native.Wait(handle, .06);
                    if (evt.Id is Native.EventId.EndFile or Native.EventId.Shutdown or Native.EventId.Overflow) break;
                    if (!started && evt.Id == Native.EventId.PlaybackRestart)
                    {
                        if (!Native.MatchesTimeline(handle, source.Edition, duration)) break;
                        if (!Native.Read(handle, "current-tracks/audio", t => t["id"].Int64 == source.Aid &&
                            (source.Index == null || t["ff-index"].Kind == Native.Format.Int64 &&
                                t["ff-index"].Int64 == source.Index))) break;
                        started = true;
                        Native.Check(Native.Set(handle, "pause", "no"));
                    }
                    if (!started) continue;
                    double pts = Native.Number(handle, "audio-pts");
                    if (pts <= 0) pts = Native.Number(handle, "time-pos");
                    bool eof = Native.Flag(handle, "eof-reached");
                    if (pts >= start && pts > Through && pts <= duration + 1 && Current)
                    {
                        // Only bridge packet rounding at a real end of file.
                        if (eof && bytes.DiskWrittenUntil >= source.Length && pts >= duration - .5)
                        {
                            pts = duration;
                            Interlocked.Exchange(ref _lastEdge, source.Length);
                        }
                        Volatile.Write(ref _through, Math.Min(pts, duration));
                        deadline = Environment.TickCount64 + 5000;
                    }
                    if (eof) break;
                }
            }
            catch (Exception e) when (e is MpvException or IOException or InvalidDataException or OperationCanceledException)
            {
                // Unsupported tracks and sparse inputs leave the primary
                // player's native cache clock authoritative.
            }
            finally
            {
                // More data can arrive between the timed-out stream callback
                // and EOF being signalled to the player. Do not lose this edge.
                long edge = Edge;
                FinishedAt = edge >= 0 ? edge : bytes.DiskWrittenUntil;
                if (input.MissingOffset >= 0 && !bytes.Contains(input.MissingOffset)) Missing = input.MissingOffset;
                Cancel();
                if (handle != 0) Native.Destroy(handle);
                GC.KeepAlive(input);
                _stop.Dispose();
            }
        }
    }
}
