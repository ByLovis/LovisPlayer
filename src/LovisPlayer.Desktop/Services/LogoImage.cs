using System.Buffers;
using System.Windows.Media.Imaging;

namespace LovisPlayer.Desktop.Services;

/// <summary>Prepare only declared Emby title PNGs, on the image cache worker. Remove
/// transparent padding without stretching the artwork or changing its colours.</summary>
internal static class LogoImage
{
    private static readonly DependencyProperty NeedsLightProperty = DependencyProperty.RegisterAttached(
        "NeedsLight", typeof(bool), typeof(LogoImage), new PropertyMetadata(false));

    internal static bool NeedsLight(BitmapSource source) => (bool)source.GetValue(NeedsLightProperty);

    internal static BitmapSource Prepare(BitmapSource source)
    {
        int w = source.PixelWidth, h = source.PixelHeight;
        if (w < 8 || h < 4 || (long)w * h > 2_400_000)
            throw new InvalidDataException("片名图尺寸不合适。");
        var bitmap = source.Format == PixelFormats.Bgra32 ? source :
            new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        int stride = w * 4;
        int left = w, right = -1, top = h, bottom = -1, solid = 0, light = 0;
        var pixels = ArrayPool<byte>.Shared.Rent(h * stride);
        try
        {
            bitmap.CopyPixels(pixels, stride, 0);
            for (int y = 0; y < h; y++)
            {
                for (int x = 0, p = y * stride; x < w; x++, p += 4)
                {
                    if (pixels[p + 3] < 32) continue;
                    left = Math.Min(left, x);
                    right = Math.Max(right, x);
                    top = Math.Min(top, y);
                    bottom = y;
                    if (pixels[p + 3] < 100) continue;
                    solid++;
                    if (pixels[p] + pixels[p + 1] * 6 + pixels[p + 2] * 3 >= 1190) light++;
                }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(pixels, clearArray: true); }

        // Some reverse proxies return an opaque poster or a transparent placeholder on 404.
        if (solid < 20 || solid > .975 * w * h || right - left < 7 || bottom - top < 3)
            throw new InvalidDataException("缺少可用的透明片名图。");
        var bounds = new Int32Rect(Math.Max(0, left - 2), Math.Max(0, top - 2), 0, 0);
        bounds.Width = Math.Min(w, right + 3) - bounds.X;
        bounds.Height = Math.Min(h, bottom + 3) - bounds.Y;
        var result = new CroppedBitmap(source, bounds);
        if (light < solid * .2) result.SetValue(NeedsLightProperty, true);
        result.Freeze();
        return result;
    }
}
