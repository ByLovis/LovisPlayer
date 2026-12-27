using System.Buffers;
using System.Runtime.InteropServices;

namespace LovisPlayer.Core;

public readonly record struct DanmakuSprite(
    int Index, DanmakuComment Comment, int Row, double Width, double End, double InitialX, double Velocity)
{
    public double LeftAt(double seconds) => InitialX + Velocity * (seconds - Comment.Seconds);
}

/// <summary>
/// Places time-ordered comments on independent lanes in device-independent pixels.
/// All lifetimes and positions depend solely on the media clock.
/// </summary>
public sealed class DanmakuScheduler
{
    public const int MaxVisible = 96;
    private const int MaxCandidatesPerFrame = 2048;
    private const int MaxMeasuresPerFrame = 128;
    private const double Gap = 16;

    private readonly IReadOnlyList<DanmakuComment> _comments;
    private readonly Func<DanmakuComment, double> _measure;
    private readonly double _width;
    private readonly double _duration;
    private readonly SearchValues<string>? _blocked;
    private readonly List<DanmakuSprite> _active = new(MaxVisible);
    private readonly DanmakuSprite[] _lanes;
    private int _next;
    private double _last = double.NegativeInfinity;

    /// <param name="comments">Sorted by time, as returned by DanmakuLoader.</param>
    /// <param name="options">Duration, density and keyword filter. Recreate the scheduler after editing.</param>
    /// <param name="width">The visible width, in the same units used by measure.</param>
    /// <param name="rows">Number of full lines that fit within the configured vertical area.</param>
    /// <param name="measure">Compute the rendered width only once there is space for the candidate.</param>
    public DanmakuScheduler(IReadOnlyList<DanmakuComment> comments, DanmakuOptions options,
        double width, int rows, Func<DanmakuComment, double> measure)
    {
        _comments = comments;
        _measure = measure;
        _width = double.IsFinite(width) ? Math.Max(width, 1) : 1;
        _duration = double.IsFinite(options.Duration) ? Math.Clamp(options.Duration, 2, 30) : 8;
        _lanes = new DanmakuSprite[Math.Clamp(Math.Min(rows, options.MaxRows), 0, 48)];
        if (!string.IsNullOrWhiteSpace(options.BlockedWords))
        {
            var words = options.BlockedWords.Split(['\n', '\r', ';', '；', ',', '，', '|', '、'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (words.Length != 0) _blocked = SearchValues.Create(words, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>The returned span is valid until the next call.</summary>
    public ReadOnlySpan<DanmakuSprite> Advance(double seconds)
    {
        if (_lanes.Length == 0 || !double.IsFinite(seconds)) return [];
        // A pause or a rate change can put the decoder just behind the interpolated clock.
        // Replaying the window would give live messages new rows after their neighbours left.
        if (seconds < _last && _last - seconds <= .35 &&
            (_next == 0 || _comments[_next - 1].Seconds <= seconds) &&
            !CrossedExpiry(seconds, _duration) && (_duration <= 5 || !CrossedExpiry(seconds, 5)))
        {
            _last = seconds;
            return CollectionsMarshal.AsSpan(_active);
        }
        if (seconds < _last || seconds - _last >= _duration)
        {
            Array.Clear(_lanes);
            _active.Clear();
            _next = UpperBound(seconds, _duration);
        }
        _last = seconds;
        for (int i = _active.Count - 1; i >= 0; i--)
        {
            if (seconds >= _active[i].End)
            {
                _active[i] = _active[^1];
                _active.RemoveAt(_active.Count - 1);
            }
        }
        if (_next < _comments.Count && _comments[_next].Seconds <= seconds)
        {
            // Prefer fresh messages to a burst of stale ones after seeks or malformed dense input.
            int limit = UpperBound(seconds);
            int measures = 0;
            for (int i = Math.Max(_next, limit - MaxCandidatesPerFrame);
                 i < limit && _active.Count < MaxVisible && measures < MaxMeasuresPerFrame; i++)
            {
                Place(i, seconds, ref measures);
            }
            _next = limit;
        }
        return CollectionsMarshal.AsSpan(_active);
    }

    private bool CrossedExpiry(double seconds, double lifetime)
    {
        int end = UpperBound(_last, lifetime);
        return end > 0 && _comments[end - 1].Seconds + lifetime > seconds;
    }

    private int UpperBound(double seconds, double offset = 0)
    {
        int low = 0, high = _comments.Count;
        while (low < high)
        {
            int mid = low + (high - low) / 2;
            if (_comments[mid].Seconds + offset <= seconds) low = mid + 1;
            else high = mid;
        }
        return low;
    }

    private void Place(int index, double now, ref int measures)
    {
        var comment = _comments[index];
        double start = comment.Seconds;
        bool stationary = comment.Mode is DanmakuMode.Top or DanmakuMode.Bottom;
        double end = start + (stationary ? Math.Min(5, _duration) : _duration);
        if (end <= now || !double.IsFinite(start) || start < 0 ||
            string.IsNullOrEmpty(comment.Text) || comment.Text.Length > DanmakuParser.MaxTextLength ||
            (_blocked != null && comment.Text.AsSpan().ContainsAny(_blocked))) return;

        int selected = -1;
        double oldestEnd = double.PositiveInfinity;
        double width = 0;
        for (int i = 0; i < _lanes.Length; i++)
        {
            int row = comment.Mode == DanmakuMode.Bottom ? _lanes.Length - 1 - i : i;
            ref readonly var tail = ref _lanes[row];
            if (tail.End <= start)
            {
                selected = row;
                break;
            }
            if (stationary || tail.Comment.Mode != comment.Mode || tail.End >= oldestEnd) continue;

            // The distance between two moving messages is linear. Test both ends
            // of their shared lifetime: entry of the new one and exit of the old one.
            double elapsed = start - tail.Comment.Seconds;
            if (elapsed * Math.Abs(tail.Velocity) < tail.Width + Gap) continue;
            if (width == 0)
            {
                measures++;
                width = _measure(comment);
                if (width <= 0 || !double.IsFinite(width)) return;
            }
            if (elapsed * (_width + width) / _duration < width + Gap) continue;
            selected = row;
            oldestEnd = tail.End;
        }
        if (selected < 0) return;
        if (width == 0)
        {
            measures++;
            width = _measure(comment);
            if (width <= 0 || !double.IsFinite(width)) return;
        }

        double speed = (_width + width) / _duration;
        (double x, double velocity) = comment.Mode switch
        {
            DanmakuMode.Reverse => (-width, speed),
            DanmakuMode.Scroll => (_width, -speed),
            _ => ((_width - width) / 2, 0d)
        };
        var sprite = new DanmakuSprite(index, comment, selected, width, end, x, velocity);
        _lanes[selected] = sprite;
        _active.Add(sprite);
    }
}
