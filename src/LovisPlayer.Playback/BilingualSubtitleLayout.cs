using LovisPlayer.Core;

namespace LovisPlayer.Playback;

/// <summary>Shared picture-relative metrics for libass and the speech overlay.</summary>
public static class BilingualSubtitleLayout
{
    public const string Font = "Microsoft YaHei UI";
    internal const int CanvasHeight = 720;
    internal const int TargetHeight = 43;
    internal const int SourceHeight = 32;
    internal const int SideMargin = 24;
    public const double HorizontalInset = SideMargin / 1280d;
    // ASS measures line height. WPF measures the em square (YaHei UI has
    // 2048 units per em and a 2080 + 521 unit ascent/descent).
    public const double TargetEm = TargetHeight * 2048d / (CanvasHeight * 2601d);
    public const double SourceRatio = (double)SourceHeight / TargetHeight;
    public static int Position(int percent) => percent == PlaybackOptions.DefaultSubtitlePosition ? 99 : percent;
}
