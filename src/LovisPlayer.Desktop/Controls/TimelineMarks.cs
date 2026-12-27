using LovisPlayer.Playback;

namespace LovisPlayer.Desktop.Controls;

/// <summary>One retained drawing for all non-interactive marks. A window resize
/// only repaints a changed rail, without rebuilding a tree of chapter controls.</summary>
internal sealed class TimelineMarks : FrameworkElement
{
    private IReadOnlyList<PlaybackChapter> _chapters = [];
    private double _duration;
    private SkipCue? _intro, _credits;

    internal void Update(IReadOnlyList<PlaybackChapter> chapters, double duration, SkipCue? intro, SkipCue? credits)
    {
        if (ReferenceEquals(_chapters, chapters) && _duration == duration && _intro == intro && _credits == credits)
            return;
        _chapters = chapters;
        _duration = duration;
        _intro = intro;
        _credits = credits;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = RenderSize.Width;
        if (width < 20 || !double.IsFinite(_duration) || _duration <= 0) return;
        double center = RenderSize.Height / 2;
        var ink = ColorOf("#BA0C0D0D");
        int count = Math.Min(_chapters.Count, 250);
        for (int i = 0; i < count; i++)
        {
            double t = _chapters[i].Seconds;
            if (t > 0 && t < _duration)
                dc.DrawRectangle(ink, null, new Rect(width * (t / _duration), center - 3, 1.5, 6));
        }

        DrawCue(_intro);
        DrawCue(_credits);

        void DrawCue(SkipCue? cue)
        {
            if (cue == null) return;
            double x = width * Math.Clamp(cue.Start / _duration, 0, 1);
            double end = width * Math.Clamp(cue.Target / _duration, 0, 1);
            if (end <= x) return;
            // Keep skip ranges below the white playhead rail, even before playback starts.
            double length = Math.Min(width - x, Math.Max(2, end - x));
            dc.DrawRoundedRectangle(ColorOf("#80000000"), null, new Rect(x, center + 4, length, 4), 2, 2);
            dc.DrawRoundedRectangle(ColorOf("#A6FFFFFF"), null, new Rect(x, center + 5, length, 2), 1, 1);
        }
    }
}
