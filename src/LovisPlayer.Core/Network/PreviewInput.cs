namespace LovisPlayer.Core;

/// <summary>Shared across scroll cancellations and retries for one version of a video.</summary>
public sealed class VideoPreviewBudget(int blocksUsed = 0, Action? chargeBlock = null)
{
    public const int Limit = 2 * 1024 * 1024;
    private const int BlockSize = 256 * 1024;
    public const int MaxBlocks = Limit / BlockSize;
    private int _remaining = Limit - Math.Clamp(blocksUsed, 0, MaxBlocks) * BlockSize;
    public int Remaining => Volatile.Read(ref _remaining);

    // Reserve before sending, even if the reader disappears between the headers and the body.
    internal int Reserve()
    {
        if (Interlocked.Add(ref _remaining, -BlockSize) < 0)
        {
            Interlocked.Add(ref _remaining, BlockSize);
            throw new EndOfStreamException();
        }
        chargeBlock?.Invoke();
        return BlockSize;
    }
}

/// <summary>A seekable input for one decoder. Only the compressed thumbnail goes into the artwork cache.</summary>
public sealed class PreviewInput
{
    private readonly List<(long Offset, byte[] Bytes)> _blocks = [];
    private readonly Func<long, CancellationToken, Task<(byte[] Bytes, long Total)>>? _read;
    private long _length;
    public long Length => _length;

    public PreviewInput(byte[] image)
    {
        _blocks.Add((0, image));
        _length = image.Length;
    }

    private PreviewInput(Func<long, CancellationToken, Task<(byte[] Bytes, long Total)>> read) => _read = read;

    /// <param name="http">A client without automatic redirects, cookies, decompression or response draining.</param>
    public static async Task<PreviewInput> OpenAsync(HttpClient http, FileResource target, VideoPreviewBudget budget,
        CancellationToken ct)
    {
        if (!Uri.TryCreate(target.Address, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.IsLoopback || uri.UserInfo.Length != 0 || target.Headers.Count != 0)
            throw new InvalidDataException("无效的预览地址。");
        var file = new WebMedia(uri);
        var input = new PreviewInput((offset, token) => MediaRelay.PreviewBlockAsync(http, file, budget, offset, token));
        await input.ReadAsync(0, ct).ConfigureAwait(false);
        return input;
    }

    // The stream callback is single-reader. Retain previous blocks for index lookups and backward seeks.
    public async ValueTask<ArraySegment<byte>> ReadAsync(long offset, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (offset < 0 || _length != 0 && offset >= _length) return default;
        foreach (var (start, bytes) in _blocks)
        {
            long index = offset - start;
            if (index >= 0 && index < bytes.Length)
                return new ArraySegment<byte>(bytes, (int)index, bytes.Length - (int)index);
        }

        if (_read == null) return default;
        var (block, total) = await _read(offset, ct).ConfigureAwait(false);
        if (_length != 0 && total != _length) throw new InvalidDataException("网盘文件已变化。");
        _length = total;
        _blocks.Add((offset, block));
        return new ArraySegment<byte>(block);
    }
}

public sealed partial class MediaRelay
{
    internal static async Task<(byte[] Bytes, long Total)> PreviewBlockAsync(HttpClient http, WebMedia file,
        VideoPreviewBudget budget, long from, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        int count = budget.Reserve();
        // Use the same strict partial-response and redirect checks as episode preloading. Never
        // hand an ignored range, manifest, unchecked stream, or signed URL to the preview decoder.
        using var part = await OpenRangeAsync(http, file, null, from, checked(from + count - 1), ct)
            .ConfigureAwait(false) ?? throw new InvalidDataException("网盘不支持有限范围预览。");
        var data = new byte[checked((int)(part.Last - from + 1))];
        await using var stream = await part.Response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await stream.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        return (data, part.Total);
    }
}
