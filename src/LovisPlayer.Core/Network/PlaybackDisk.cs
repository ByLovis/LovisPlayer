using Microsoft.Win32.SafeHandles;

namespace LovisPlayer.Core;

/// <summary>
/// Single producer and playback consumer, plus read-only extraction cursors.
/// All public offsets are absolute source offsets. Only committed bytes are
/// observable. The physical file never grows beyond FileLimitBytes.
/// </summary>
public sealed class PlaybackDisk : IDisposable
{
    private const long MiB = 1024L * 1024;
    private readonly Lock _gate = new();
    private SafeFileHandle? _file;
    private TaskCompletionSource? _readable, _writable;
    private long _length, _fileSize, _origin, _start, _consumed, _written, _generation;
    private bool _completed, _failed, _disposed;

    public PlaybackDisk(int capacityMiB)
    {
        if (capacityMiB is <= 0 or > VideoCachePolicy.MaxMiB) throw new ArgumentOutOfRangeException(nameof(capacityMiB));
        CapacityBytes = capacityMiB * MiB;
        FileLimitBytes = CapacityBytes + Math.Clamp(capacityMiB / 16, 16, 64) * MiB;
    }

    public long CapacityBytes { get; }
    public long FileLimitBytes { get; }
    // File length (including retired pages), distinct from unread bytes.
    public long FileBytes { get { lock (_gate) return _file == null ? 0 : _fileSize; } }
    public long Length { get { lock (_gate) return _length; } }
    public long Generation { get { lock (_gate) return _generation; } }
    public long Start { get { lock (_gate) return _start; } }
    public long Consumed { get { lock (_gate) return _consumed; } }
    public long Written { get { lock (_gate) return _written; } }
    public long ForwardBytes { get { lock (_gate) return _file == null ? 0 : _written - _consumed; } }
    public bool Available { get { lock (_gate) return _file != null; } }
    public bool Failed { get { lock (_gate) return _failed; } }

    public bool Contains(long offset)
    {
        lock (_gate) return _file != null && offset >= _start && offset < _written;
    }

    // Only a contiguous, committed range proves coverage. After a seek or
    // ring rotation the last packet handed to the decoder must be inside
    // that range. A tail index probe or the producer reaching EOF alone
    // cannot prove that the gap ahead of the playhead has been filled.
    public bool CoversRemainder(long length, long? packetOffset)
    {
        lock (_gate) return _file != null && _length == length && _written == length &&
            (_start == 0 || packetOffset >= _start && packetOffset < _written);
    }

    // On promotion the preload writer has stopped. Keep its committed prefix
    // in place, including the file handle's existing delete-on-close policy.
    internal bool Adopt(SafeFileHandle file, long committed, long length)
    {
        lock (_gate)
        {
            if (_failed || _disposed || _file != null || committed <= 0 || committed > CapacityBytes || committed > length)
                return false;
            _length = length;
            _fileSize = _written = committed;
            _generation++;
            _file = file;
            return true;
        }
    }

    // Called from native stream callbacks. A simultaneous overwrite or seek
    // invalidates the read, even if the file system completed it successfully.
    public int Copy(long offset, Span<byte> destination)
    {
        SafeFileHandle file;
        long generation, physical;
        int length;
        lock (_gate)
        {
            if (_file == null || offset < _start || offset >= _written || destination.IsEmpty) return 0;
            file = _file;
            generation = _generation;
            physical = (offset - _origin) % FileLimitBytes;
            length = (int)Math.Min(destination.Length, Math.Min(_written - offset, FileLimitBytes - physical));
        }
        try
        {
            int count = RandomAccess.Read(file, destination[..length], physical);
            lock (_gate) return generation == _generation && offset >= _start ? count : 0;
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { return 0; }
    }

    // Owned exclusively by one HTTP transfer. The relay serializes attempts
    // to move the playback cursor, while Copy remains available to decoders.
    internal bool Begin(long first, long length, bool reuse)
    {
        lock (_gate)
        {
            if (_failed || _disposed || first < 0 || first >= length) return false;
            if (reuse && (_file == null || length != _length || first < _start || first >= _written)) return false;
            if (_file == null)
            {
                try
                {
                    string path = Path.GetTempPath();
                    var drive = new DriveInfo(Path.GetPathRoot(path)!);
                    if (drive.AvailableFreeSpace < Math.Min(length, FileLimitBytes) + 512 * MiB)
                    {
                        _failed = true;
                        return false;
                    }
                    _file = File.OpenHandle(Path.Combine(path, Path.GetRandomFileName()), FileMode.CreateNew,
                        FileAccess.ReadWrite, FileShare.None, FileOptions.RandomAccess | FileOptions.Asynchronous |
                        FileOptions.DeleteOnClose);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
                {
                    _failed = true;
                    return false;
                }
            }
            // Moving the cursor in a still-contiguous file leaves the
            // decoder's already confirmed timestamps valid.
            if (!reuse)
            {
                _origin = _start = _written = first;
                _generation++;
            }
            _length = length;
            _consumed = first;
            _completed = false;
            return true;
        }
    }

    private static Task Wait(ref TaskCompletionSource? signal) =>
        (signal ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    private static void Pulse(ref TaskCompletionSource? signal)
    {
        signal?.TrySetResult();
        signal = null;
    }

    internal async ValueTask AppendAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        while (!data.IsEmpty)
        {
            ct.ThrowIfCancellationRequested();
            SafeFileHandle file;
            int count;
            long physical;
            Task? wait = null;
            lock (_gate)
            {
                file = _file ?? throw new ObjectDisposedException(nameof(PlaybackDisk));
                if (data.Length > _length - _written) throw new InvalidDataException("Unexpected media response length.");
                long free = Math.Max(0, CapacityBytes - (_written - _consumed));
                physical = (_written - _origin) % FileLimitBytes;
                count = (int)Math.Min(data.Length, Math.Min(free, FileLimitBytes - physical));
                if (count == 0) wait = Wait(ref _writable);
                // Retire before issuing overlapping writes. Do not advance the
                // high watermark until the whole block is actually on file.
                else _start = Math.Max(_start, _written + count - FileLimitBytes);
            }
            if (wait != null)
            {
                await wait.WaitAsync(ct).ConfigureAwait(false);
                continue;
            }
            try { await RandomAccess.WriteAsync(file, data[..count], physical, ct).ConfigureAwait(false); }
            catch (Exception e) when (!ct.IsCancellationRequested && e is IOException or UnauthorizedAccessException)
            {
                Invalidate();
                throw;
            }
            lock (_gate)
            {
                if (_file == null) throw new ObjectDisposedException(nameof(PlaybackDisk));
                _fileSize = Math.Max(_fileSize, physical + count);
                _written += count;
                Pulse(ref _readable);
            }
            data = data[count..];
        }
    }

    internal void EndWriting()
    {
        lock (_gate)
        {
            _completed = true;
            Pulse(ref _readable);
        }
    }

    // Bytes remain pinned while a socket write is blocked. Only the playback
    // consumer advances the low watermark; independent decoder reads do not.
    internal async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            Task? wait = null;
            long physical;
            int count;
            SafeFileHandle file;
            lock (_gate)
            {
                if (_file == null) return 0;
                file = _file;
                physical = (_consumed - _origin) % FileLimitBytes;
                count = (int)Math.Min(buffer.Length, Math.Min(_written - _consumed, FileLimitBytes - physical));
                if (count == 0)
                {
                    if (_completed) return 0;
                    wait = Wait(ref _readable);
                }
            }
            if (wait != null)
            {
                await wait.WaitAsync(ct).ConfigureAwait(false);
                continue;
            }
            try
            {
                int read = await RandomAccess.ReadAsync(file, buffer[..count], physical, ct).ConfigureAwait(false);
                if (read > 0) return read;
                throw new EndOfStreamException();
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                Invalidate();
                return 0;
            }
        }
    }

    internal void CommitRead(int count)
    {
        lock (_gate)
        {
            _consumed += count;
            Pulse(ref _writable);
        }
    }

    public void Invalidate() => Close(true);
    public void Dispose() => Close(false);

    private void Close(bool failed)
    {
        SafeFileHandle? file;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _failed = failed;
            _generation++;
            file = _file;
            _file = null;
            Pulse(ref _readable);
            Pulse(ref _writable);
        }
        file?.Dispose();
    }
}
