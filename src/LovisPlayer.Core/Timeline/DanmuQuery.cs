using System.Globalization;
using System.Text.RegularExpressions;

namespace LovisPlayer.Core;

/// <summary>Match only human-readable metadata. Never derive a query from a stream URL or an on-disk path.</summary>
public sealed record DanmuQuery(string Title, string MatchName)
{
    private static readonly Regex Credential = new(
        @"(?:token|api[_-]?key|auth(?:orization)?|password|pwd|signature|sign|secret|cookie)\s*[:=]|" +
        @"(?:token|api[_-]?key|bearer|authorization)[\s_-]+\S+|[a-z0-9_\-]{32,}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public int? Season { get; init; }
    public int? Episode { get; init; }
    public bool HasEpisode => Season.HasValue && Episode.HasValue;

    public static string? SearchTitle(MediaItem item)
    {
        var title = (item.IsEpisode ? item.SeriesName : item.Name)?.Trim();
        return !string.IsNullOrEmpty(title) && IsSafe(title) ? title : null;
    }

    public static DanmuQuery? FromMedia(MediaItem item)
    {
        if (SearchTitle(item) is not { } title) return null;
        if (item.IsEpisode)
        {
            var parts = DanmuTitle.Parse(title);
            if (parts.Invalid ||
                (parts.Season.HasValue && item.ParentIndexNumber.HasValue && parts.Season != item.ParentIndexNumber) ||
                (parts.Episode.HasValue && item.IndexNumber.HasValue && parts.Episode != item.IndexNumber)) return null;
            return Series(parts.Name, item.ParentIndexNumber ?? parts.Season, item.IndexNumber ?? parts.Episode);
        }
        string match = item.ProductionYear is >= 1800 and <= 2200
            ? string.Create(CultureInfo.InvariantCulture, $"{title} ({item.ProductionYear})") : title;
        return IsSafe(match) ? new(title, match) : null;
    }

    public static DanmuQuery? FromFileTitle(string title)
    {
        title = title.Trim();
        if (!IsSafe(title)) return null;
        if (FileLibrary.IsMedia(title)) title = Path.GetFileNameWithoutExtension(title).Trim();
        if (!IsSafe(title)) return null;
        var parts = DanmuTitle.Parse(title);
        if (parts.Invalid) return null;
        if (parts.Season == null && parts.Episode == null) return new(title, title);
        return Series(parts.Name.Replace('.', ' ').Replace('_', ' '), parts.Season, parts.Episode);
    }

    private static DanmuQuery? Series(string title, int? season, int? episode)
    {
        if (!IsSafe(title) || season is not >= 0 || episode is not > 0) return null;
        var match = string.Create(CultureInfo.InvariantCulture, $"{title} S{season:D2}E{episode:D2}");
        return IsSafe(match) ? new(title, match) { Season = season, Episode = episode } : null;
    }

    /// <summary>Use the current episode only while the user is searching for this same show.</summary>
    public static DanmuQuery ForSearch(string keyword, DanmuQuery? current)
    {
        keyword = keyword.Trim();
        Validate(keyword);
        var parts = DanmuTitle.Parse(keyword);
        if (parts.Invalid || !IsSafe(parts.Name)) return new(keyword, keyword);
        if (current != null && DanmuTitle.SameName(current.Title, parts.Name) &&
            (!parts.Season.HasValue || parts.Season == current.Season) &&
            (!parts.Episode.HasValue || parts.Episode == current.Episode)) return current;
        return new(parts.Name, keyword) { Season = parts.Season, Episode = parts.Episode };
    }

    internal bool SameShow(DanmuProgram program) => !program.Info.Invalid &&
        !DanmuTitle.IsMovie(program.Description) && DanmuTitle.SameName(Title, program.Info.Name);

    public bool Matches(DanmuProgram program) => Season != null && SameShow(program) &&
        MatchesSeason(program.Info.Season, program.Season, null);

    public bool Matches(DanmuEpisode episode)
    {
        if (!HasEpisode || episode.Movie) return false;
        var show = episode.Series ?? DanmuTitle.Parse(episode.Title, service: true);
        var chapter = episode.Info;
        if (episode.Title.Length == 0 && chapter.Season.HasValue) show = chapter;
        if (show.Invalid || chapter.Invalid || !DanmuTitle.SameName(Title, show.Name) ||
            !MatchesSeason(show.Season, episode.Season, chapter.Season)) return false;
        if ((chapter.Season.HasValue || chapter.Episode.HasValue) && chapter.Name.Length > 0)
        {
            if (!DanmuTitle.SameName(Title, chapter.Name)) return false;
            if (show.Year.HasValue && chapter.Year.HasValue && show.Year != chapter.Year) return false;
        }
        // Some providers number a preview or alternate cut as a regular episode. Conflicting evidence is unsafe.
        return (chapter.Episode ?? episode.Number ?? show.Episode) == Episode &&
            (episode.Number == null || episode.Number == Episode) && (show.Episode == null || show.Episode == Episode);
    }

    // An unnumbered anime can represent its first season. Later seasons and specials require explicit evidence.
    private bool MatchesSeason(int? show, int? field, int? chapter) =>
        (show ?? field ?? chapter ?? 1) == Season &&
        (field == null || field == Season) && (chapter == null || chapter == Season);

    public static void Validate(string value)
    {
        if (!IsSafe(value))
            throw new ArgumentException("请仅填写片名或剧名，不能包含链接、目录或访问令牌。");
    }

    internal static bool CanSendTemplateField(string field, bool identifier)
    {
        if (field.Length == 0) return true;
        if (!identifier) return IsSafe(field);
        // Existing templates can use opaque Emby IDs, including GUIDs and one encoded slash.
        return field.Length <= 128 && !field.StartsWith('/') && !field.Contains("..") &&
               field.Count(c => c == '/') <= 1 &&
               field.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or '+' or '/');
    }

    private static bool IsSafe(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 256) return false;
        // Reject both direct and percent-encoded links or credentials in server-supplied titles.
        for (int i = 0; i <= 2; i++)
        {
            name = name.Normalize(System.Text.NormalizationForm.FormKC);
            if (name.IndexOfAny(['/', '\\', '=']) >= 0 || name.Any(char.IsControl) ||
                (name.Length > 1 && name[1] == ':' && char.IsAsciiLetter(name[0])) ||
                Credential.IsMatch(name)) return false;
            string decoded = Uri.UnescapeDataString(name);
            if (decoded == name) return true;
            name = decoded;
        }
        return false;
    }
}
