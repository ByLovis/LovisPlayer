using System.Numerics;

namespace LovisPlayer.Core;

/// <summary>One playback resource. Copy reads only bytes already delivered by the relay.</summary>
public sealed class PlaybackBytes(int capacityMiB)
{
    private const int MiB = 1024 * 1024;
    private const int PageSize = 64 * 1024;
    private const int MaxMiB = 384;
    private const int Reservation = 2 * MiB / PageSize; // Each edge and the disjoint probe queue.
    // 64 KiB for data, 8 KiB for exact coverage, 1 KiB reserved for indexing.
    private const int PageCost = 73 * 1024;
    private const int MaxPages = MaxMiB * MiB / PageCost;
    private int _limit = Math.Clamp(capacityMiB, 0, MaxMiB) * MiB / PageCost;
    private long _forwardPages;
    private readonly Lock _gate = new();
    private readonly Dictionary<long, LinkedListNode<Page>> _pages = [];
    private readonly LinkedList<Page> _rolling = new(), _probes = new();
    private long _length, _next, _generation;

    public long Length { get { lock (_gate) return _length; } }

    // Called from the player clock. Never wait for a relay copy or allocate pages here.
    // A seek or a draining buffer must not shrink the high-water mark.
    public void ConfigureForward(long bytes)
    {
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
            return offset >= 0 && offset < _length && _pages.TryGetValue(offset / PageSize, out var node) &&
                node.Value.Contains((int)(offset % PageSize));
    }

    public void Store(long offset, long total, ReadOnlySpan<byte> data)
    {
        if (Volatile.Read(ref _limit) == 0 || offset < 0 || offset >= total || data.IsEmpty || data.Length > total - offset) return;
        long generation;
        bool probe;
        lock (_gate)
        {
            if (_length != total)
            {
                Reset();
                _length = total;
            }
            generation = _generation;
            probe = offset != _next;
            _next = offset + data.Length;
        }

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
            return copied;
        }
    }

    public void Clear()
    {
        lock (_gate) Reset();
    }

    private void Reset()
    {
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

    private bool IsEdge(long number, int edge) => number < edge || (_length - 1) / PageSize - number < edge;

    private LinkedListNode<Page> TakeVictim(long incoming, int edge)
    {
        // When mpv reads further ahead than fits here, a pure FIFO would continually
        // evict the playhead. Approximate it from the forward byte count. Protect
        // at most 128 MiB at the 384 MiB cap, leaving plenty of rolling candidates.
        long forward = Volatile.Read(ref _forwardPages);
        bool crowded = _pages.Count == MaxPages && forward >= MaxPages - 3 * Reservation;
        long playhead = Math.Max(0, incoming - forward);
        while (true)
        {
            var node = _rolling.First!;
            _rolling.RemoveFirst();
            long page = node.Value.Number;
            if (IsEdge(page, edge)) continue; // The budget may have grown since insertion.
            if (!crowded || page < playhead - 32 * MiB / PageSize || page >= playhead + 96 * MiB / PageSize)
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
