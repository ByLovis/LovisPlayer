using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LovisPlayer.Core;

/// <summary>Extract only explicit season and episode markers. Years, provider IDs and release tags are not episode numbers.</summary>
internal readonly partial record struct DanmuTitle(
    string Name, int? Season, int? Episode, int? Year, string Source, bool Invalid)
{
    private const string Digits = @"[0-9〇零一二两兩三四五六七八九十百千]{1,8}";
    private const RegexOptions IgnoreCase = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    // Require two episode digits and both token boundaries so 1920x1080 and 5.1x264
    // cannot be mistaken for a compact season/episode pair.
    [GeneratedRegex(
        @"(?<![a-z0-9])(?<s>[0-9]{1,2})x(?<e>[0-9]{2})(?![a-z0-9])|" +
        @"第\s*(?<s>" + Digits + @")\s*季|第\s*(?<e>" + Digits + @")\s*[集话話回]|" +
        @"(?:(?<![a-z])season\s*|(?<![a-z])s\s*|s(?=\d{1,3}[\s._-]*e))(?<s>\d{1,3})(?!\d)|" +
        @"(?<![a-z])(?:episode|ep?)[\s._-]*(?<e>\d{1,4})(?!\d)", IgnoreCase)]
    private static partial Regex Markers();

    [GeneratedRegex(@"\bfrom\s+([a-z0-9_-]{1,40})\s*$", IgnoreCase)]
    private static partial Regex Provider();

    [GeneratedRegex(@"^\s*(?:【[^】]{1,30}】|\[[a-z0-9_-]{1,30}\])\s*", IgnoreCase)]
    private static partial Regex Prefix();

    [GeneratedRegex(@"【([^【】\s]{0,8}(?:剧|动漫|动画片?|国创|电影|剧场版|综艺|TV|OVA|少儿|纪录片))】\s*$", IgnoreCase)]
    private static partial Regex Category();

    [GeneratedRegex(@"\(((?:19|20)[0-9]{2})\)")]
    private static partial Regex YearTag();

    [GeneratedRegex(@"[\s._·:：\-]+")]
    private static partial Regex Separators();

    [GeneratedRegex(@"(?:预告|花絮|陪看|精剪|片段|幕后|解说|特辑|彩蛋|先导片|trailer|teaser)", IgnoreCase)]
    private static partial Regex Extra();

    [GeneratedRegex(@"(?:特别篇|特別篇|番外篇?|(?<![a-z])(?:ova|oad|specials?|sp)(?![a-z]))", IgnoreCase)]
    private static partial Regex Special();

    [GeneratedRegex(@"^(\d{1,3}|0\d{3})(?:$|[\s:：、集话話-]|\.(?!\d))")]
    private static partial Regex LeadingEpisode();

    [GeneratedRegex(@"^\s*[-~至]\s*(?:[Ee]\s*)?[0-9]{1,4}(?![0-9pPiI])")]
    private static partial Regex Range();

    public static DanmuTitle Parse(string raw, bool service = false, bool episode = false)
    {
        string text = raw.Normalize(NormalizationForm.FormKC).Trim();
        bool invalid = false;
        string source = "";
        if (service)
        {
            invalid = Extra().IsMatch(text);
            var suffix = Provider().Match(text);
            if (suffix.Success)
            {
                source = suffix.Groups[1].Value;
                text = text[..suffix.Index];
            }
            text = Prefix().Replace(text, "");
            var kind = Category().Match(text);
            if (kind.Success)
            {
                invalid |= IsMovie(kind.Groups[1].Value);
                text = text[..kind.Index];
            }
        }
        var yearTag = YearTag().Match(text);
        int? year = yearTag.Success ? int.Parse(yearTag.Groups[1].Value, CultureInfo.InvariantCulture) : null;
        if (service) text = YearTag().Replace(text, "");

        int? season = null, number = null;
        if (service && Special().IsMatch(text))
        {
            season = 0;
            text = Special().Replace(text, "").Trim();
        }
        int first = text.Length;
        foreach (Match marker in Markers().Matches(text))
        {
            first = Math.Min(first, marker.Index);
            if (marker.Groups["s"] is { Success: true } seasonPart)
            {
                var value = ReadNumber(seasonPart.Value);
                if (value == null || season != null && value != season) invalid = true;
                season = value;
            }
            if (marker.Groups["e"] is { Success: true } episodePart)
            {
                var value = ReadNumber(episodePart.Value);
                if (value is null or 0 || number != null && value != number ||
                    Range().IsMatch(text.AsSpan(marker.Index + marker.Length))) invalid = true;
                number = value;
            }
        }
        if (episode && number == null && LeadingEpisode().Match(text) is { Success: true } leading)
        {
            first = 0;
            number = ReadNumber(leading.Groups[1].Value);
            if (Range().IsMatch(text.AsSpan(leading.Groups[1].Length))) invalid = true;
        }

        // Only drop trailing filename/release information on the request side. Show names in the
        // catalog must match in full, so a reunion, spin-off or other edition never wins by prefix.
        string name = service && !episode ? Markers().Replace(text, "") : text[..Math.Min(first, text.Length)];
        if (!service && first < text.Length) name = YearTag().Replace(name, "");
        if (service || first < text.Length) name = name.Trim(' ', '\t', '-', '.', '_', ':', '·', '[', ']', '(', ')', '【', '】');
        return new(name, season, number, year, source, invalid);
    }

    public static bool IsMovie(string kind) => kind.EndsWith("电影", StringComparison.Ordinal) ||
        kind.Equals("movie", StringComparison.OrdinalIgnoreCase) || kind == "剧场版";

    public static bool SameName(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return false;
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
        string key = Separators().Replace(YearTag().Replace(a, ""), "");
        return key.Length != 0 && string.Equals(key, Separators().Replace(YearTag().Replace(b, ""), ""),
            StringComparison.OrdinalIgnoreCase);
    }

    public static int? ReadNumber(string value)
    {
        if (value.Length is 0 or > 10) return null;
        if (value.Length > 2 && value[0] == '第' && "集話话回季".Contains(value[^1])) value = value[1..^1].Trim();
        if (value.Length is 0 or > 8) return null;
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n)) return n;
        // Both digit-by-digit (〇五) and positional (一百零五) Chinese notation occur in titles.
        int total = 0, digits = 0, lastUnit = 10000;
        foreach (char c in value)
        {
            int unit = c switch { '十' => 10, '百' => 100, '千' => 1000, _ => 0 };
            if (unit != 0)
            {
                if (unit >= lastUnit || digits > 9 || (digits == 0 && (unit != 10 || total != 0))) return null;
                total += Math.Max(1, digits) * unit;
                lastUnit = unit;
                digits = 0;
                continue;
            }
            int digit = c switch { '〇' => 0, '两' or '兩' => 2, _ => "零一二三四五六七八九".IndexOf(c) };
            if (digit < 0) return null;
            digits = digits * 10 + digit;
        }
        return digits < lastUnit ? total + digits : null;
    }
}
