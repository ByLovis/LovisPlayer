using System.Numerics;

namespace LovisPlayer.Core;

/// <summary>One playback resource. Copy reads only bytes already delivered by the relay.</summary>
public sealed class PlaybackBytes(int capacityMiB, int readAheadMiB = 0, bool preferDisk = false)
{
    private const int MiB = 1024 * 1024;
    private const int PageSize = 64 * 1024;
    private const int MaxMiB = 128;
    private const int Reservation = 2 * MiB / PageSize; // Default per edge and disjoint probe queue.
    // A trailing MP4 index can span several MiB. The next media range replaces
    // its disk window, so retain these pages within the existing metadata cap.
    private const int TrailerPages = 5 * MiB / PageSize;
    // 64 KiB for data, 8 KiB for exact coverage, 1 KiB reserved for indexing.
    private const int PageCost = 73 * 1024;
    private const int MaxPages = MaxMiB * MiB / PageCost;
    private int _limit = Math.Clamp(capacityMiB, 0, preferDisk ? 12 : MaxMiB) * MiB / PageCost;
    private long _forwardPages;
    private readonly Lock _gate = new();
    private readonly Dictionary<long, LinkedListNode<Page>> _pages = [];
    private readonly LinkedList<Page> _rolling = new(), _probes = new();
    private long _length, _next, _generation;
    private readonly int _backlogLimit = Math.Clamp(readAheadMiB, 0, VideoCachePolicy.MaxMiB) * (MiB / PageSize);
    private readonly Queue<(double End, long Offset)> _checkpoints = new();
    private long _releaseBefore, _lastOffset, _resumeAt;
    private double _lastEnd;
    private bool _closed, _preserve, _discontinuous;
    private ExtractionBacklog? _backlog;

    public long Length { get { lock (_gate) return _length; } }
    public long StoredBytes { get { lock (_gate) return (long)_pages.Count * PageCost; } }
    public long SpilledBytes { get { lock (_gate) return _backlog?.Written ?? 0; } }
    public PlaybackDisk? Disk { get; } = preferDisk && readAheadMiB > 0 ? new(readAheadMiB) : null;
    public bool DiskActive => Disk?.Available == true;
    public long DiskWrittenUntil => Disk?.Written ?? 0;
    public long DiskReadUntil => Disk?.Consumed ?? 0;

    // An engine timestamp is observed a little after its bytes leave the
    // relay. Only retire overflow behind BOTH readers, leaving seek/preroll
    // room. Never infer media time from the file's average bitrate.
    public void TrackExtraction(double position, double end, double through)
    {
        if (Disk != null) return;
        lock (_gate)
        {
            if (_closed || _backlogLimit == 0) return;
            _preserve = true;
            if (_length <= 0) return;
            long offset = _next / PageSize;
            if (_discontinuous || end < _lastEnd - 1 || offset < _lastOffset)
            {
                _checkpoints.Clear();
                _releaseBefore = _lastOffset = 0;
                _lastEnd = 0;
                _backlog?.ReleaseBefore(0);
                _discontinuous = false;
                // A short index probe at EOF is not forward playback data.
                // Only pair cache time with a subsequent sequential delivery.
                _resumeAt = _next;
                return;
            }
            if (_next == _resumeAt) return;
            if (end > _lastEnd && offset > 0)
            {
                _checkpoints.Enqueue((end, offset));
                _lastEnd = end;
                _lastOffset = offset;
            }
            double done = Math.Max(position, Math.Min(end, through));
            // An MKV seek may reopen a previous cluster. A fixed byte margin
            // alone is too short for high bitrate tracks and subtitle overlap.
            while (_checkpoints.TryPeek(out var point) && point.End <= done - 10)
            {
                _releaseBefore = Math.Max(0, point.Offset - 16 * MiB / PageSize);
                _checkpoints.Dequeue();
            }
            // Bound history even on a damaged or unsupported track.
            while (_checkpoints.Count > 8192) _checkpoints.Dequeue();
            _backlog?.ReleaseBefore(_releaseBefore);
        }
    }

    public void SuspendExtraction()
    {
        lock (_gate)
        {
            if (!_preserve) return;
            _preserve = false;
            _discontinuous = true;
            _backlog?.ReleaseBefore(long.MaxValue);
        }
    }

    // Called from the player clock. Never wait for a relay copy or allocate pages here.
    // A seek or a draining buffer must not shrink the high-water mark.
    public void ConfigureForward(long bytes)
    {
        // A server can decline byte ranges. In that case the native queue
        // is small but we still need matching pages for the track readers.
        if (DiskActive) return;
        bytes = Math.Max(0, bytes);
        long forward = Math.Min(bytes, MaxMiB * MiB);
        int target = (int)Math.Min(MaxPages, (forward + forward / 4 + 24 * MiB) / PageCost);
        int limit = Volatile.Read(ref _limit);
        while (limit < target)
        {
            int previous = Interlocked.CompareExchange(ref _limit, target, limit);
            if (previous == limit) break;
            limit = previous;
        }
        Volatile.Write(ref _forwardPages, bytes / PageSize);
    }

    public bool Contains(long offset)
    {
        lock (_gate)
        {
            if (offset < 0 || offset >= _length) return false;
            if (_pages.TryGetValue(offset / PageSize, out var node) &&
                node.Value.Contains((int)(offset % PageSize)) || _backlog?.Contains(offset / PageSize) == true) return true;
        }
        return Disk?.Contains(offset) == true;
    }

    public void Store(long offset, long total, ReadOnlySpan<byte> data)
    {
        if (Volatile.Read(ref _limit) == 0 || offset < 0 || offset >= total || data.IsEmpty || data.Length > total - offset) return;
        long generation;
        bool probe;
        lock (_gate)
        {
            if (_closed) return;
            if (_length != total)
            {
                Reset();
                _length = total;
            }
            generation = _generation;
            probe = offset != _next;
            _discontinuous |= probe;
            _next = offset + data.Length;
        }

        // Keep container headers, tail indexes and short disjoint probes.
        // The large sequential range already has a random-access backing.
        if (DiskActive && !probe && offset >= Reservation * PageSize && offset + data.Length <= total - TrailerPages * PageSize &&
            Disk!.Contains(offset) && Disk.Contains(offset + data.Length - 1)) return;

        // Keep the lock short even for a large preloaded range. A concurrent
        // reset must not let a partial write reappear on the new resource.
        while (!data.IsEmpty)
        {
            int start = (int)(offset % PageSize);
            int take = Math.Min(data.Length, PageSize - start);
            lock (_gate)
            {
                if (generation != _generation) return;
                WritablePage(offset / PageSize, probe).Write(start, data[..take]);
            }
            probe = false;
            data = data[take..];
            offset += take;
        }
    }

    /// <summary>Returns the contiguous prefix only. A hole is a cache miss, never silence.</summary>
    public int Copy(long offset, Span<byte> destination)
    {
        ExtractionBacklog? backlog;
        lock (_gate)
        {
            if (offset < 0 || offset >= _length) return 0;
            int copied = 0;
            while (!destination.IsEmpty && _pages.TryGetValue(offset / PageSize, out var node))
            {
                int start = (int)(offset % PageSize);
                int take = Math.Min(destination.Length, PageSize - start);
                int bytes = node.Value.Read(start, destination[..take]);
                copied += bytes;
                if (bytes != take) break;
                offset += bytes;
                destination = destination[bytes..];
            }
            if (copied > 0 || destination.IsEmpty) return copied;
            backlog = _backlog;
        }
        // Disk I/O only on a decoder thread, never under the relay lock.
        return DiskActive ? Disk!.Copy(offset, destination) : backlog?.Read(offset, destination) ?? 0;
    }

    public void Clear()
    {
        lock (_gate) Reset();
        Disk?.Invalidate();
    }

    public Task CloseAsync()
    {
        lock (_gate)
        {
            _closed = true;
            var completion = _backlog?.Completion ?? Task.CompletedTask;
            Reset();
            return Disk == null ? completion : Task.WhenAll(completion, Task.Run(Disk.Dispose));
        }
    }

    private void Reset()
    {
        _backlog?.Complete();
        _backlog = null;
        _checkpoints.Clear();
        _releaseBefore = _lastOffset = _resumeAt = 0;
        _discontinuous = false;
        _lastEnd = 0;
        _generation++;
        _length = _next = 0;
        _pages.Clear();
        _rolling.Clear();
        _probes.Clear();
    }

    private Page WritablePage(long number, bool probe)
    {
        int limit = Volatile.Read(ref _limit);
        int edge = Math.Min(Reservation, limit / 3);
        if (!_pages.TryGetValue(number, out var node))
        {
            if (_pages.Count < limit) node = new(new Page());
            else
            {
                node = TakeVictim(number, edge);
                _pages.Remove(node.Value.Number);
                if (_preserve && node.Value.Number >= _releaseBefore && node.Value.Full)
                {
                    _backlog ??= new(PageSize, _backlogLimit);
                    _backlog.Preserve(node.Value.Number, node.Value.Bytes);
                }
                node.Value.Invalidate();
            }
            node.Value.Number = number;
            _pages.Add(number, node);
        }

        // Keep header and trailer metadata out of the eviction queues. Preserve
        // the first page of recent disjoint ranges for demuxer index probes.
        probe |= node.List == _probes;
        node.List?.Remove(node);
        if (IsEdge(number, edge)) return node.Value;
        (probe ? _probes : _rolling).AddLast(node);
        if (_probes.Count > Math.Min(Reservation, limit / 8))
        {
            var oldest = _probes.First!;
            _probes.RemoveFirst();
            _rolling.AddLast(oldest);
        }
        return node.Value;
    }

    private bool IsEdge(long number, int edge)
    {
        // Leave space for the head, disjoint probes and rolling pages even
        // when a caller supplies a smaller budget than the usual 12 MiB.
        int tail = Disk == null ? edge : Math.Min(TrailerPages + 1, Volatile.Read(ref _limit) / 2);
        return number < edge || (_length - 1) / PageSize - number < tail;
    }

    private LinkedListNode<Page> TakeVictim(long incoming, int edge)
    {
        // When mpv reads further ahead than fits here, a pure FIFO would continually
        // evict the playhead. Approximate it from the forward byte count. Protect
        // at most 32 MiB at the 128 MiB cap, leaving plenty of rolling candidates.
        long forward = Volatile.Read(ref _forwardPages);
        bool crowded = _pages.Count == MaxPages && forward >= MaxPages - 3 * Reservation;
        long playhead = Math.Max(0, incoming - forward);
        while (true)
        {
            var node = _rolling.First!;
            _rolling.RemoveFirst();
            long page = node.Value.Number;
            if (IsEdge(page, edge)) continue; // The budget may have grown since insertion.
            if (!crowded || page < playhead - 8 * MiB / PageSize || page >= playhead + 24 * MiB / PageSize)
                return node;
            _rolling.AddLast(node);
        }
    }

    private sealed class Page
    {
        public long Number;
        private readonly byte[] _data = new byte[PageSize];
        private readonly ulong[] _valid = new ulong[PageSize / 64];
        private int _prefix;
        public bool Full => _prefix == PageSize || !_valid.AsSpan().ContainsAnyExcept(ulong.MaxValue);
        public ReadOnlySpan<byte> Bytes => _data;

        public void Invalidate()
        {
            _prefix = 0;
            Array.Clear(_valid);
        }

        public bool Contains(int offset) => (_valid[offset / 64] & (1UL << (offset % 64))) != 0;

        public void Write(int start, ReadOnlySpan<byte> data)
        {
            data.CopyTo(_data.AsSpan(start));
            if (start <= _prefix) _prefix = Math.Max(_prefix, start + data.Length);
            int last = start + data.Length - 1;
            int firstWord = start / 64, lastWord = last / 64;
            ulong from = ulong.MaxValue << (start % 64);
            ulong to = ulong.MaxValue >> (63 - last % 64);
            if (firstWord == lastWord) _valid[firstWord] |= from & to;
            else
            {
                _valid[firstWord] |= from;
                _valid.AsSpan(firstWord + 1, lastWord - firstWord - 1).Fill(ulong.MaxValue);
                _valid[lastWord] |= to;
            }
        }

        public int Read(int start, Span<byte> destination)
        {
            // Sequential packets normally fill a whole page. Walk coverage
            // bits only for fragments beyond the known contiguous prefix.
            int count = Math.Max(0, _prefix - start);
            while (count < destination.Length)
            {
                int at = start + count;
                int run = BitOperations.TrailingZeroCount(~(_valid[at / 64] >> (at % 64)));
                if (run == 0) break;
                count += run;
            }
            count = Math.Min(count, destination.Length);
            _data.AsSpan(start, count).CopyTo(destination);
            return count;
        }
    }
}
