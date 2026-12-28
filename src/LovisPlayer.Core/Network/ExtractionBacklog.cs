using System.Buffers;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace LovisPlayer.Core;

/// <summary>
/// Holds only complete pages evicted before track extraction caught up.
/// A stalled disk cannot stall the playback connection or grow the RAM queue.
/// </summary>
internal sealed class ExtractionBacklog
{
    private const int PagesPerFile = 256; // 16 MiB per independently disposable extent
    private const int MaxPending = 128;
    private readonly int _pageSize, _maxFiles;
    private readonly Lock _gate = new();
    private readonly Dictionary<long, byte[]> _pending = [];
    private readonly SortedDictionary<long, Extent> _files = [];
    private readonly Channel<long> _writes = Channel.CreateUnbounded<long>(new() { SingleReader = true });
    private long _written, _floor;
    private bool _stopping;

    private sealed class Extent : IDisposable
    {
        internal readonly SafeFileHandle Handle = File.OpenHandle(
            Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.None, FileOptions.DeleteOnClose | FileOptions.RandomAccess);
        internal readonly bool[] Ready = new bool[PagesPerFile];
        public void Dispose() => Handle.Dispose();
    }

    internal ExtractionBacklog(int pageSize, int maxPages)
    {
        _pageSize = pageSize;
        _maxFiles = Math.Max(1, (maxPages + PagesPerFile - 1) / PagesPerFile);
        Completion = Task.Run(DrainAsync);
    }

    internal Task Completion { get; }
    internal long Written => Interlocked.Read(ref _written);

    internal void Preserve(long page, ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            if (_stopping || page < _floor || _pending.Count >= MaxPending ||
                _pending.ContainsKey(page) || Present(page) != null) return;
            byte[] copy = ArrayPool<byte>.Shared.Rent(_pageSize);
            data.CopyTo(copy);
            _pending.Add(page, copy);
            _writes.Writer.TryWrite(page);
        }
    }

    internal void ReleaseBefore(long firstPage)
    {
        lock (_gate)
        {
            if (!_stopping && _floor / PagesPerFile != firstPage / PagesPerFile) _writes.Writer.TryWrite(-1);
            _floor = firstPage;
        }
    }

    private Extent? Present(long page) =>
        _files.TryGetValue(page / PagesPerFile, out var file) && file.Ready[page % PagesPerFile] ? file : null;

    internal bool Contains(long page)
    {
        lock (_gate) return !_stopping && (_pending.ContainsKey(page) || Present(page) != null);
    }

    internal int Read(long offset, Span<byte> target)
    {
        long page = offset / _pageSize;
        int start = (int)(offset % _pageSize);
        int count = Math.Min(target.Length, _pageSize - start);
        Extent? file;
        lock (_gate)
        {
            if (_stopping) return 0;
            if (_pending.TryGetValue(page, out var pending))
            {
                pending.AsSpan(start, count).CopyTo(target);
                return count;
            }
            file = Present(page);
        }
        if (file == null) return 0;
        try { return RandomAccess.Read(file.Handle, target[..count], page % PagesPerFile * _pageSize + start); }
        catch (Exception e) when (e is ObjectDisposedException or IOException) { return 0; }
    }

    internal void Complete()
    {
        lock (_gate)
        {
            _stopping = true;
            _writes.Writer.TryComplete();
        }
    }

    private async Task DrainAsync()
    {
        try
        {
            await foreach (long page in _writes.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (page < 0)
                {
                    Trim();
                    continue;
                }
                byte[] data;
                Extent? extent;
                long key = page / PagesPerFile;
                lock (_gate)
                {
                    if (_stopping) break;
                    data = _pending[page];
                    _files.TryGetValue(key, out extent);
                }
                if (page >= Volatile.Read(ref _floor))
                {
                    if (extent == null)
                    {
                        Trim(makeRoom: true);
                        extent = new();
                        lock (_gate) _files.Add(key, extent);
                    }
                    RandomAccess.Write(extent.Handle, data.AsSpan(0, _pageSize), page % PagesPerFile * _pageSize);
                    Interlocked.Add(ref _written, _pageSize);
                    lock (_gate) extent.Ready[page % PagesPerFile] = true;
                }
                lock (_gate) _pending.Remove(page);
                ArrayPool<byte>.Shared.Return(data, clearArray: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // No disk space / access. Keep the normal memory path available.
        }
        finally
        {
            Complete();
            foreach (var file in _files.Values) file.Dispose();
            foreach (var data in _pending.Values) ArrayPool<byte>.Shared.Return(data, clearArray: true);
            lock (_gate)
            {
                _files.Clear();
                _pending.Clear();
            }
        }
    }

    private void Trim(bool makeRoom = false)
    {
        while (true)
        {
            Extent? old;
            lock (_gate)
            {
                if (_files.Count == 0) return;
                long key = _files.Keys.First();
                if (key >= _floor / PagesPerFile && (!makeRoom || _files.Count < _maxFiles)) return;
                _files.Remove(key, out old);
            }
            old!.Dispose();
        }
    }
}
