using System.Windows.Media.Imaging;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

internal static class ThumbnailTests
{
    internal static async Task RunAsync()
    {
        string folder = Path.Combine(AppContext.BaseDirectory, "Assets");
        string sample = Path.Combine(folder, "HDR10.mp4");
        if (!File.Exists(sample)) throw new FileNotFoundException("Missing bundled silent HDR10 test clip.");

        foreach (string path in new[]
        {
            "", "HDR10.mp4", @"D:HDR10.mp4", @"\\127.0.0.1\unused\HDR10.mp4",
            @"\\?\" + sample, @"\\.\" + sample, new Uri(sample).AbsoluteUri,
            "https://example.invalid/a.mp4", sample + ":ads.mp4", sample + ".lnk", sample + ".strm",
            sample + ".m3u8", sample + ".iso", sample + ".srt", sample + ".avs", sample + ".mpd", sample + "\0.mp4"
        })
        {
            var rejected = LocalThumbnails.TryLoadAsync(path, 240, default);
            if (!rejected.IsCompletedSuccessfully || (await rejected).Length != 0)
                throw new InvalidOperationException("Non-local or unsupported thumbnail input reached the worker queue.");
        }

        foreach (string path in new[]
        {
            Path.Combine(folder, ".", "HDR10.mp4"), Path.Combine(folder, "..", "Assets", "HDR10.mp4"),
            Path.Combine(folder, Guid.NewGuid().ToString("N") + ".mp4")
        })
        {
            if ((await LocalThumbnails.TryLoadAsync(path, 240, default)).Length != 0)
                throw new InvalidOperationException("Invalid thumbnail path returned image data.");
        }

        if ((await LocalThumbnails.TryLoadAsync(sample, 0, default)).Length != 0)
            throw new InvalidOperationException("Thumbnail accepted zero output width.");
        var canceled = new CancellationToken(canceled: true);
        try
        {
            await LocalThumbnails.TryLoadAsync(sample, 240, canceled);
            throw new InvalidOperationException("Thumbnail ignored cancellation.");
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken == canceled) { }

        // HEVC decoding by the Windows shell is optional. Both fallback and a decodable PNG are valid.
        byte[] data = await LocalThumbnails.TryLoadAsync(sample, 320, default).WaitAsync(TimeSpan.FromSeconds(8));
        if (data.Length == 0) return;
        using var input = new MemoryStream(data, writable: false);
        var png = new PngBitmapDecoder(input, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
        var frame = png.Frames.Single();
        if (frame.PixelWidth is <= 0 or > 1024 || frame.PixelHeight is <= 0 or > 1024)
            throw new InvalidDataException("Shell returned an invalid thumbnail size.");
    }
}
