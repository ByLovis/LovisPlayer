using System.Windows.Media.Imaging;
using LovisPlayer.Playback;

namespace LovisPlayer.Desktop.Services;

/// <summary>One thumbnail per account and file revision, shared by the poster wall and list.</summary>
internal sealed class PikPakArtwork(FileLibrary files, ArtCache cache, HttpClient? injected) : IDisposable
{
    private const int Edge = 480;
    private const int ThumbnailLimit = 2 * 1024 * 1024;
    private const int SmallImageLimit = 8 * 1024 * 1024;
    internal const int PhotoLimit = 32 * 1024 * 1024;
    private readonly SemaphoreSlim _decoders = new(2);
    private readonly HttpClient _video = injected ?? new HttpClient(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        MaxResponseDrainSize = 0,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    });

    private static string Identity(LibrarySource source, LibraryEntry entry) =>
        $"{source.Key}/{FileLibrary.PikPakFileId(entry.Path)}/{entry.Modified?.UtcTicks}/{entry.Size}";

    internal static string CacheTag(LibrarySource source, LibraryEntry entry) => $"pikpak/v1/{Identity(source, entry)}/{Edge}";

    // History may reuse an existing thumbnail but must not initiate a new drive request.
    public static Artwork? FromHistory(LibrarySource source, HistoryEntry entry) =>
        entry.PosterTag is { } tag && tag.StartsWith($"pikpak/v1/{source.Key}/", StringComparison.Ordinal)
            ? new(tag, Edge, _ => Task.FromResult(Array.Empty<byte>())) : null;

    public Artwork? For(LibrarySource source, LibraryEntry entry)
    {
        if (!entry.IsImage && !entry.IsVideo && entry.Poster == null && entry.PosterPath == null) return null;
        return new Artwork(CacheTag(source, entry), Edge,
            ct => ThumbnailAsync(source, entry, ct), VisibleOnly: true);
    }

    private async Task<byte[]> ThumbnailAsync(LibrarySource source, LibraryEntry entry, CancellationToken ct)
    {
        // Validate the pixels before committing. A stale signed URL or an HTML error page must
        // not hide the refreshed thumbnail, a companion cover, or the automatic frame fallback.
        if (entry.Poster is { } url && await TryImageAsync(new(url), ThumbnailLimit, ct).ConfigureAwait(false) is { } direct)
            return direct;
        if (entry.PosterPath is { } path)
        {
            try
            {
                var cover = await files.ResolveAsync(source, path, ct).ConfigureAwait(false);
                if (await TryImageAsync(cover, SmallImageLimit, ct).ConfigureAwait(false) is { } poster) return poster;
            }
            catch (Exception e) when (Optional(e, ct)) { }
        }
        if (!entry.IsImage && !entry.IsVideo) return [];
        try
        {
            var fresh = await files.PikPakThumbnailAsync(source, entry.Path, ct).ConfigureAwait(false);
            if (fresh != null && fresh.Address != entry.Poster &&
                await TryImageAsync(fresh, ThumbnailLimit, ct).ConfigureAwait(false) is { } remote) return remote;
        }
        catch (Exception e) when (Optional(e, ct)) { }

        ct.ThrowIfCancellationRequested();
        if (entry.IsImage)
        {
            if (entry.Size > SmallImageLimit) return [];
            var picture = await files.ResolveAsync(source, entry.Path, ct).ConfigureAwait(false);
            return await TryImageAsync(picture, SmallImageLimit, ct).ConfigureAwait(false) ?? [];
        }

        await _decoders.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            var budget = cache.PreviewBudget(Identity(source, entry));
            if (budget.Remaining <= 0) return [];
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            var token = timeout.Token;
            var file = await files.ResolveAsync(source, entry.Path, token).ConfigureAwait(false);
            var input = await PreviewInput.OpenAsync(_video, file, budget, token).ConfigureAwait(false);
            var frame = await PreviewFrame.ReadAsync(input, Edge, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return Encode(Bitmap(frame), new JpegBitmapEncoder { QualityLevel = 86 });
        }
        finally { _decoders.Release(); }
    }

    private static bool Optional(Exception e, CancellationToken ct) =>
        !ct.IsCancellationRequested && e is not OutOfMemoryException;

    private async Task<byte[]?> TryImageAsync(FileResource file, int limit, CancellationToken ct)
    {
        try
        {
            var bytes = await files.ReadFileAsync(file, limit, ct).ConfigureAwait(false);
            var image = await DecodeAsync(bytes, Edge, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            // Strip EXIF and avoid persisting the original photo or its signed link.
            return Encode(image, new PngBitmapEncoder());
        }
        catch (Exception e) when (Optional(e, ct)) { return null; }
    }

    public async Task<BitmapSource> PhotoAsync(LibrarySource source, LibraryEntry entry, CancellationToken ct)
    {
        if (source.Kind != SourceKind.PikPak || !entry.IsImage) throw new ArgumentException("请选择网盘图片。");
        if (entry.Size > PhotoLimit) throw new InvalidDataException("图片超过 32 MiB。");
        var file = await files.ResolveAsync(source, entry.Path, ct).ConfigureAwait(false);
        var data = await files.ReadFileAsync(file, PhotoLimit, ct).ConfigureAwait(false);
        return await Task.Run(() => DecodeAsync(data, 4096, ct), ct).ConfigureAwait(false);
    }

    private async Task<BitmapSource> DecodeAsync(byte[] data, int edge, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try { return ArtCache.DecodeBitmap(data, edge, photo: true); }
        catch (Exception e) when (Optional(e, ct) && ModernImage(data))
        {
            // Some Windows installations have no WebP / HEIF codec. Decode only a recognized
            // in-memory image here, never an arbitrary response or an external reference.
            await _decoders.WaitAsync(ct).ConfigureAwait(false);
            try { return Bitmap(await PreviewFrame.ReadAsync(new(data), edge, ct).ConfigureAwait(false)); }
            finally { _decoders.Release(); }
        }
    }

    private static bool ModernImage(ReadOnlySpan<byte> data) =>
        data.Length >= 12 && (data.StartsWith("RIFF"u8) && data[8..12].SequenceEqual("WEBP"u8) ||
        data[4..].StartsWith("ftypavif"u8) || data[4..].StartsWith("ftypheic"u8) || data[4..].StartsWith("ftypmif1"u8));

    private static BitmapSource Bitmap(PreviewFrame frame)
    {
        var bitmap = BitmapSource.Create(frame.Width, frame.Height, 96, 96, PixelFormats.Bgr32,
            null, frame.Bgr32, frame.Width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static byte[] Encode(BitmapSource image, BitmapEncoder encoder)
    {
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    public void Dispose()
    {
        if (injected == null) _video.Dispose();
    }
}
