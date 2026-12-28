using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;

namespace LovisPlayer.Desktop.Services;

internal sealed record Artwork(string Key, int Width, Func<CancellationToken, Task<byte[]>> Load, bool IsLogo = false,
    bool VisibleOnly = false)
{
    public static Artwork? Server(EmbyClient client, ArtReference? art) => art == null ? null :
        new($"emby/{client.Server.Key}/{art.ItemId}/{art.Type}/{art.Index}/{art.Tag}/{art.Size}", art.Size, ct => client.ImageAsync(art, ct), art.Type == "Logo");

    public static Artwork? Server(EmbyClient client, MediaItem item, ArtworkType type, int width) =>
        Server(client, EmbyClient.Artwork(item, type, width));

    public static Artwork? File(PlayerServices app, LibrarySource source, LibraryEntry entry, int width)
    {
        if (source.Kind == SourceKind.PikPak) return app.PikPakArt.For(source, entry);
        var files = app.Files;
        if (entry.Poster == null && entry.PosterPath == null)
            return entry.IsDisc ? null : Local(files, source, entry.Path, width, entry.Modified?.Ticks);
        string? identity = entry.PosterPath ?? entry.Poster;
        var key = $"file/{source.Key}/{identity}/{entry.Modified?.Ticks}/{width}";
        return new(key, width, async ct =>
        {
            FileResource resource = entry.PosterPath != null
                ? await files.ResolveAsync(source, entry.PosterPath, ct).ConfigureAwait(false)
                : new(entry.Poster!);
            return await files.ReadFileAsync(resource, 12 * 1024 * 1024, ct).ConfigureAwait(false);
        });
    }

    public static Artwork? Local(FileLibrary files, LibrarySource? source, string path, int width, long? stamp = null)
    {
        if (source?.Kind is not (null or SourceKind.Folder) || FileLibrary.IsStream(path) ||
            (source?.Address ?? path).StartsWith(@"\\", StringComparison.Ordinal) ||
            path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase)) return null;
        return new($"local/{source?.Key}/{path}/{stamp}/{width}", width, async ct =>
        {
            if (!LocalThumbnails.IsFixedVolume(source?.Address ?? path)) return [];
            string local = source == null ? path : (await files.ResolveAsync(source, path, ct).ConfigureAwait(false)).Address;
            return await LocalThumbnails.TryLoadAsync(local, width, ct).ConfigureAwait(false);
        });
    }
}

/// <summary>Decoded, frozen bitmaps in a byte-bounded LRU, plus a bounded compressed disk cache.</summary>
internal sealed class ArtCache : IDisposable
{
    private const long MaxMemory = 108L * 1024 * 1024;
    private const long MaxDisk = 480L * 1024 * 1024;
    private readonly string _folder;
    private string _generation = "";
    private string Marker => Path.Combine(_folder, ".generation");
    private readonly Dictionary<string, LinkedListNode<(string Key, BitmapSource Bitmap, long Size)>> _memory = [];
    private readonly LinkedList<(string Key, BitmapSource Bitmap, long Size)> _lru = [];
    private sealed class Request
    {
        internal readonly CancellationTokenSource Lifetime = new();
        internal Task<BitmapSource?> Work = null!;
        internal int Readers;
    }

    // Contended cache access must yield, never synchronously block WPF during layout.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _commits = new(1, 1);
    private readonly Dictionary<string, Request> _pending = [];
    private readonly SemaphoreSlim _transfers = new(6);
    private Task _maintenance;
    private int _disposed;
    private long _bytes;
    private int _added;

    public ArtCache(string folder)
    {
        _folder = folder;
        Directory.CreateDirectory(folder);
        if (File.Exists(Marker))
        {
            try
            {
                string value = File.ReadAllText(Marker);
                _generation = Guid.TryParseExact(value, "N", out var id) ? id.ToString("N") : Guid.NewGuid().ToString("N");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _generation = Guid.NewGuid().ToString("N"); }
        }
        _maintenance = Task.Run(Trim);
    }

    private string CacheKey(string key) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(_generation + "/" + key)));

    // One zero byte per reserved range. A cancelled or unsuccessful decode cannot get a fresh
    // allowance by switching layouts, reopening the directory or restarting the application.
    internal VideoPreviewBudget PreviewBudget(string identity)
    {
        string path = Path.Combine(_folder, CacheKey(identity) + ".probe");
        var file = new FileInfo(path);
        int used = file.Exists ? (int)Math.Min(file.Length, VideoPreviewBudget.MaxBlocks) : 0;
        return new(used, () =>
        {
            using var counter = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            if (counter.Length >= VideoPreviewBudget.MaxBlocks) throw new EndOfStreamException();
            counter.WriteByte(0);
        });
    }

    public async Task<BitmapSource?> GetAsync(Artwork art, CancellationToken ct, bool memoryOnly = false)
    {
        ct.ThrowIfCancellationRequested();
        string key;
        Request pending;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return null;
            key = CacheKey(art.Key);
            if (_memory.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                return node.Value.Bitmap;
            }
            if (memoryOnly) return null;
            if (!_pending.TryGetValue(key, out pending!))
            {
                pending = new();
                _pending.Add(key, pending);
                var barrier = _maintenance;
                pending.Work = Task.Run(() => LoadAsync(key, art, barrier, pending.Lifetime.Token));
            }
            pending.Readers++;
        }
        finally { _gate.Release(); }
        try { return await pending.Work.WaitAsync(ct).ConfigureAwait(false); }
        finally
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (--pending.Readers == 0)
                {
                    if (ReferenceEquals(_pending.GetValueOrDefault(key), pending)) _pending.Remove(key);
                    _ = RetireAsync(pending);
                }
            }
            finally { _gate.Release(); }
        }
    }

    private static async Task RetireAsync(Request request)
    {
        if (!request.Work.IsCompleted) await request.Lifetime.CancelAsync().ConfigureAwait(false);
        try { await request.Work.ConfigureAwait(false); }
        finally { request.Lifetime.Dispose(); }
    }

    private async Task<BitmapSource?> LoadAsync(string key, Artwork art, Task barrier, CancellationToken ct)
    {
        bool acquired = false;
        try
        {
            await barrier.WaitAsync(ct).ConfigureAwait(false);
            await _transfers.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;
            string file = Path.Combine(_folder, key + ".art");
            BitmapSource? result = null;
            try
            {
                var info = new FileInfo(file);
                if (info.Exists && info.Length <= 12 * 1024 * 1024 && info.LastWriteTimeUtc > DateTime.UtcNow.AddDays(-30))
                    result = Decode(await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false), art);
            }
            catch (Exception ex) when (ex is IOException or FileFormatException or NotSupportedException or ArgumentException or InvalidDataException or UnauthorizedAccessException) { }

            if (result == null)
            {
                byte[] data = await art.Load(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (data.Length is 0 or > 12 * 1024 * 1024) return null;
                result = Decode(data, art);
                try
                {
                    // Never let a canceled or failed write leave a partially decoded image for the next page.
                    string temp = file + "." + Path.GetRandomFileName();
                    try
                    {
                        await File.WriteAllBytesAsync(temp, data, ct).ConfigureAwait(false);
                        await _commits.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            ct.ThrowIfCancellationRequested();
                            File.Move(temp, file, true);
                        }
                        finally { _commits.Release(); }
                    }
                    finally { if (File.Exists(temp)) File.Delete(temp); }
                    if (Interlocked.Increment(ref _added) % 100 == 0) Trim();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            long size = PixelBytes(result);
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                _bytes += size;
                _memory[key] = _lru.AddFirst((key, result, size));
                while (_bytes > MaxMemory && _lru.Last is { } last)
                {
                    _bytes -= last.Value.Size;
                    _memory.Remove(last.Value.Key);
                    _lru.RemoveLast();
                }
            }
            finally { _gate.Release(); }
            return result;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
        finally
        {
            if (acquired) _transfers.Release();
        }
    }

    // Cropping transparent padding keeps the backing bitmap alive.
    internal static long PixelBytes(BitmapSource source)
    {
        if (source is CroppedBitmap { Source: { } original }) source = original;
        return (long)source.PixelWidth * source.PixelHeight * 4;
    }

    private static BitmapSource Decode(byte[] data, Artwork art)
    {
        var image = DecodeBitmap(data, art.Width);
        // A transparent 404 placeholder must never poison a month's disk cache.
        return art.IsLogo ? LogoImage.Prepare(image) : image;
    }

    internal static BitmapSource DecodeBitmap(byte[] data, int width, bool photo = false)
    {
        using var input = new MemoryStream(data, writable: false);
        var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
        var frame = decoder.Frames[0];
        if (frame.PixelWidth is <= 0 or > 16384 || frame.PixelHeight is <= 0 or > 16384 ||
            (long)frame.PixelWidth * frame.PixelHeight > 64L * 1024 * 1024)
            throw new InvalidDataException("图片尺寸超出限制。");
        var image = new BitmapImage();
        image.BeginInit();
        image.StreamSource = new MemoryStream(data, writable: false);
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        if (photo && frame.PixelHeight > frame.PixelWidth)
            image.DecodePixelHeight = Math.Min(frame.PixelHeight, width);
        else if (frame.PixelHeight > frame.PixelWidth * 2)
            image.DecodePixelHeight = Math.Min(frame.PixelHeight, Math.Clamp(width * 2, 128, 2880));
        else
            image.DecodePixelWidth = Math.Min(frame.PixelWidth, width);
        image.EndInit();
        image.Freeze();
        if (photo && decoder is JpegBitmapDecoder)
        {
            try
            {
                if (frame.Metadata is BitmapMetadata meta && meta.GetQuery("/app1/ifd/{ushort=274}") is ushort orientation &&
                    orientation is >= 2 and <= 8)
                {
                    var transform = new TransformGroup();
                    if (orientation is 2 or 4 or 5 or 7) transform.Children.Add(new ScaleTransform(-1, 1));
                    transform.Children.Add(new RotateTransform(orientation switch
                    {
                        3 or 4 => 180,
                        5 or 8 => 270,
                        6 or 7 => 90,
                        _ => 0
                    }));
                    var rotated = new TransformedBitmap(image, transform);
                    rotated.Freeze();
                    return rotated;
                }
            }
            catch (Exception e) when (e is NotSupportedException or ArgumentException or System.Runtime.InteropServices.COMException) { }
        }
        return image;
    }

    public Task ClearAsync() => InvalidateAsync(clear: true);

    private async Task InvalidateAsync(bool clear)
    {
        Task maintenance;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Invalidate();
            if (!clear) return;
            var previous = _maintenance;
            // Windows may retain an old file while another process is reading it.
            // Rotate the key space first, so that file cannot be served after a restart.
            var generation = _generation = Guid.NewGuid().ToString("N");
            maintenance = _maintenance = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                string temp = Marker + "." + Path.GetRandomFileName();
                try
                {
                    await File.WriteAllTextAsync(temp, generation).ConfigureAwait(false);
                    File.Move(temp, Marker, true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                finally
                {
                    try { if (File.Exists(temp)) File.Delete(temp); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
                await _commits.WaitAsync().ConfigureAwait(false);
                try { Trim(clear: true); }
                finally { _commits.Release(); }
            });
        }
        finally { _gate.Release(); }
        await maintenance.ConfigureAwait(false);
    }

    private void Invalidate()
    {
        foreach (var request in _pending.Values) _ = request.Lifetime.CancelAsync();
        _pending.Clear();
        _memory.Clear();
        _lru.Clear();
        _bytes = 0;
    }

    private void Trim() => Trim(false);

    private void Trim(bool clear)
    {
        try
        {
            long used = 0;
            var directory = new DirectoryInfo(_folder);
            var files = directory.EnumerateFiles("*.art").Concat(directory.EnumerateFiles("*.probe"));
            foreach (var file in files.OrderByDescending(f => f.LastWriteTimeUtc))
            {
                if (clear || file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-30) || (used += file.Length) > MaxDisk)
                {
                    try { file.Delete(); }
                    catch (IOException) { }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _ = InvalidateAsync(clear: false);
    }
}
