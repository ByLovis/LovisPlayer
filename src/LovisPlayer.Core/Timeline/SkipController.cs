using System.Buffers;
using System.Text.RegularExpressions;

namespace LovisPlayer.Core;

public sealed record SkipCue(double Start, double Target, bool IsCredits, SkipMode Mode = SkipMode.Prompt)
{
    public bool Auto => Mode is SkipMode.Auto or SkipMode.Delayed;
    public string Label => IsCredits ? "跳过片尾" : "跳过片头";

    internal bool Contains(double seconds) => seconds >= Start && seconds < Target;
}

/// <summary>One controller per episode. Every position is expressed in media seconds.</summary>
public sealed partial class SkipController
{
    private enum Marker { Other, IntroStart, IntroEnd, CreditsStart }
    private readonly record struct Point(double Time, Marker Explicit, Marker Named);

    public SkipCue? Intro { get; }
    public SkipCue? Credits { get; }
    private SkipCue? _current;
    private bool _introDismissed;
    private bool _creditsDismissed;
    private bool _watchIntro, _watchCredits;
    private double _last = double.NaN;
    private double _lastSeek = double.NaN;

    public SkipController(IEnumerable<MediaChapter>? chapters, double duration, SkipRule? rule = null,
        SkipRule? fallback = null, IEnumerable<MediaChapter[]>? serverChapters = null)
    {
        bool knownLength = double.IsFinite(duration) && duration > 0;
        Point[] Points(IEnumerable<MediaChapter> source) => source
            .Where(c => c != null && c.StartPositionTicks >= 0 && (!knownLength || c.Seconds <= duration))
            .Select(c => new Point(c.Seconds, FindMarker(c.MarkerType), FindMarker(c.Name)))
            .OrderBy(c => c.Time).ToArray();
        var embedded = Points(chapters ?? []);
        var groups = (serverChapters ?? []).Select(Points).Where(p => p.Length > 0).Append(embedded).ToArray();

        SkipCue? Create(double start, double end, bool credits)
        {
            if (!double.IsFinite(start) || !double.IsFinite(end) || start < 0 || end < start + 0.5) return null;
            if (credits && start <= 0) return null;
            if (knownLength && (end > duration || (!credits && end >= duration))) return null;
            return new SkipCue(start, end, credits);
        }

        SkipCue? FromRule(SkipRule? config, bool credits)
        {
            if (config == null || !knownLength) return null;
            return credits
                ? Create(duration - config.CreditsSeconds, duration, true)
                : Create(0, config.IntroSeconds, false);
        }

        SkipCue? FromChapters(Point[] points, bool named, bool credits)
        {
            Marker Kind(Point p) => named ? p.Named : p.Explicit;
            var marker = credits ? Marker.CreditsStart : Marker.IntroStart;
            int startIndex = Array.FindIndex(points, p => Kind(p) == marker);
            if (!credits)
            {
                int endIndex = Array.FindIndex(points, p => Kind(p) == Marker.IntroEnd);
                if (endIndex >= 0)
                {
                    // An end-only marker usually starts at zero. Preserve a cold open
                    // if an embedded OP chapter supplies the missing start position.
                    if (startIndex < 0 && !named)
                        startIndex = Array.FindIndex(points, 0, endIndex, p => p.Named == Marker.IntroStart);
                    double end = points[endIndex].Time;
                    double opening = startIndex >= 0 ? points[startIndex].Time :
                        embedded.FirstOrDefault(p => p.Named == Marker.IntroStart && p.Time < end).Time;
                    return Create(opening, end, false);
                }
                // An orphaned server IntroStart is not enough evidence to skip a full chapter.
                if (!named) return null;
            }
            if (startIndex < 0) return null;

            double start = points[startIndex].Time;
            // Preserve the next chapter, including post-credits scenes and previews.
            // Server and container timestamps may differ by a frame for the same chapter.
            int next = Array.FindIndex(points, startIndex + 1, p => p.Time >= start + 0.5);
            if (points != embedded)
            {
                int boundary = Array.FindIndex(embedded, p => p.Time >= start + 0.5);
                if (boundary >= 0 && (next < 0 || embedded[boundary].Time < points[next].Time))
                    return Create(start, embedded[boundary].Time, credits);
            }
            if (next >= 0) return Create(start, points[next].Time, credits);
            return credits && knownLength ? Create(start, duration, true) : null;
        }

        (SkipCue? Cue, int Priority) Resolve(bool credits)
        {
            if (FromRule(rule, credits) is { } custom) return (custom, int.MaxValue);
            // Resolve each interval from one version at a time. Never pair the
            // opening of the default cut with the end marker of another cut.
            for (int i = 0; i < groups.Length; i++)
            {
                int rank = (groups.Length - i) * 2;
                if (FromChapters(groups[i], false, credits) is { } emby) return (emby, rank + 1);
                if (FromChapters(groups[i], true, credits) is { } chapter) return (chapter, rank);
            }
            return (rule == null ? FromRule(fallback, credits) : null, 1);
        }

        var intro = Resolve(false);
        var credits = Resolve(true);
        Intro = intro.Cue;
        Credits = credits.Cue;
        if (Intro != null && Credits != null && Intro.Target >= Credits.Start)
        {
            // Conflicting ranges must not chain together and skip the entire episode.
            if (intro.Priority <= credits.Priority) Intro = null;
            if (credits.Priority <= intro.Priority) Credits = null;
        }
    }

    /// <summary>Keep the viewer's decisions when metadata changes on the same title.
    /// A rule edit re-arms only intervals that the user actually changed.</summary>
    public void PreserveDecisions(SkipController? previous, bool rulesChanged = false)
    {
        if (previous == null) return;
        _last = previous._last;
        if (!rulesChanged) _lastSeek = previous._lastSeek;
        if (!rulesChanged || Intro == previous.Intro)
        {
            _introDismissed = previous._introDismissed;
            _watchIntro = previous._watchIntro || Intro?.Contains(_lastSeek) == true;
        }
        if (!rulesChanged || Credits == previous.Credits)
        {
            _creditsDismissed = previous._creditsDismissed;
            _watchCredits = previous._watchCredits || Credits?.Contains(_lastSeek) == true;
        }
    }

    /// <summary>A cue can be previewed across ticks, including during an automatic countdown.
    /// The caller commits it via Dismiss on either cancellation or acceptance.</summary>
    public SkipCue? Update(double seconds, SkipMode mode)
    {
        if (!double.IsFinite(seconds) || seconds < 0) return null;
        if (seconds < _last - 1) UserSeek(seconds);
        _last = seconds;
        _current = mode switch
        {
            SkipMode.Off => null,
            _ when !_introDismissed && Intro?.Contains(seconds) == true => Intro,
            _ when !_creditsDismissed && Credits?.Contains(seconds) == true => Credits,
            _ => null
        };
        if (_current == null || mode is not (SkipMode.Auto or SkipMode.Delayed) ||
            (_current.IsCredits ? _watchCredits : _watchIntro)) return _current;
        return _current with { Mode = mode };
    }

    public void Dismiss()
    {
        if (_current is { IsCredits: true }) _creditsDismissed = true;
        if (_current is { IsCredits: false }) _introDismissed = true;
        _current = null;
    }

    /// <summary>Seeking into a segment lets the viewer watch it. Keep the manual
    /// action available unless the viewer already accepted or dismissed it.</summary>
    public void UserSeek(double target)
    {
        if (!double.IsFinite(target) || target < 0) return;
        _lastSeek = _last = target;
        _current = null;
        if (Intro?.Contains(target) == true) _watchIntro = true;
        if (Credits?.Contains(target) == true) _watchCredits = true;
    }

    private static readonly SearchValues<string> Suffixes =
        SearchValues.Create([" - ", " – ", " — ", " / ", "：", ": "], StringComparison.Ordinal);

    private static Marker FindMarker(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 160) return Marker.Other;
        string name = Prefix().Replace(value.Trim(), "").ToUpperInvariant();
        int suffix = name.AsSpan().IndexOfAny(Suffixes);
        if (suffix > 0) name = name[..suffix];
        name = Separator().Replace(name, "");
        return name switch
        {
            "INTROSTART" or "INTRO" or "OP" or "OP1" or "OPENING" or "OPENINGCREDITS" or
            "OPENINGTHEME" or "片头" or "片頭" or "片头曲" or "片頭曲" or "片头开始" or "片頭開始" or
            "片头OP" or "OP片头" or "オープニング" => Marker.IntroStart,
            "INTROEND" or "OPENINGEND" or "片头结束" or "片頭結束" => Marker.IntroEnd,
            "CREDITSSTART" or "CREDITS" or "ENDCREDITS" or "CLOSINGCREDITS" or "ENDING" or
            "ENDINGTHEME" or "ED" or "ED1" or "OUTRO" or "片尾" or "片尾曲" or "片尾字幕" or
            "片尾开始" or "片尾開始" or "片尾ED" or "ED片尾" or "エンディング" => Marker.CreditsStart,
            _ => Marker.Other
        };
    }

    [GeneratedRegex(@"^(?:(?:chapter\s*)?\d+|第\s*\d+\s*章)[\s.:\-：、]+",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex Prefix();

    [GeneratedRegex(@"[\s\[\]()【】（）_\-]+", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Separator();
}
