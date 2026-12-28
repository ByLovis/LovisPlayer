using LovisPlayer.Core;

namespace LovisPlayer.Playback;

/// <summary>Shared picture-relative metrics for libass and the speech overlay.</summary>
public static class BilingualSubtitleLayout
{
    public const string Font = "Microsoft YaHei UI";
    public const bool Bold = false;
    // A pending translation uses the main style alone. Only a second line uses yellow.
    public const string TargetColor = "#F6F8F9";
    public const string SourceColor = "#FFED34";
    internal const int CanvasWidth = 1280;
    internal const int CanvasHeight = 720;
    internal const int TargetHeight = 43;
    internal const int SourceHeight = 32;
    internal const int SideMargin = 24;
    public const double HorizontalInset = (double)SideMargin / CanvasWidth;
    // ASS measures line height. WPF measures the em square (YaHei UI has
    // 2048 units per em and a 2080 + 521 unit ascent/descent).
    public const double TargetEm = TargetHeight * 2048d / (CanvasHeight * 2601d);
    public const double SourceRatio = (double)SourceHeight / TargetHeight;
    public static int Position(int percent, bool avoidMedia = false) =>
        avoidMedia ? 1 : percent == PlaybackOptions.DefaultSubtitlePosition ? 99 : percent;

    public readonly record struct OverlayMetrics(double Left, double Top, double Right, double Bottom,
        double TargetSize, double SourceSize, double TargetMaxHeight, double SourceMaxHeight);

    // libass works in picture coordinates. Map the same visible rectangle into
    // the overlay's units, independently of DPI, letterboxing and the controls.
    public static OverlayMetrics MeasureOverlay(VideoViewport vp, double width, double height, double scale, bool dual)
    {
        double x = vp.Width > 0 && vp.PictureWidth > 0 ? width / vp.Width : 0;
        double y = vp.Height > 0 && vp.PictureHeight > 0 ? height / vp.Height : 0;
        double left = Math.Max(0, vp.Left * x), right = Math.Max(0, vp.Right * x);
        double top = Math.Max(0, vp.Top * y), bottom = Math.Max(0, vp.Bottom * y);
        double side = Math.Max(0, width - left - right) * HorizontalInset;
        double pictureHeight = Math.Max(0, height - top - bottom);
        double target = Math.Clamp(pictureHeight * TargetEm * scale, 9, 320);
        double source = dual ? Math.Max(8, target * SourceRatio) : target;
        double Limit(double size, double share) => Math.Max(size * 1.35, pictureHeight * (dual ? share : .40));
        return new(left + side, top, right + side, bottom, target, source, Limit(target, .24), Limit(source, .18));
    }
}
