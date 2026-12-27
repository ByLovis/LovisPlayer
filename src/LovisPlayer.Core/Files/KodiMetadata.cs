using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace LovisPlayer.Core;

internal static class KodiMetadata
{
    public static MediaItem? Parse(string path, byte[] data)
    {
        ReadOnlySpan<byte> raw = data;
        if (raw.StartsWith("\uFEFF"u8)) raw = raw[3..];
        raw = raw.TrimStart(" \r\n\t"u8);
        // A parsing NFO may contain only a URL. Combination NFOs have a trailing URL after the XML.
        if (raw.IsEmpty || raw.StartsWith("https://"u8) || raw.StartsWith("http://"u8)) return null;
        using var xml = FileTransport.Xml(data);
        if (xml.MoveToContent() != XmlNodeType.Element) return null;
        using var subtree = xml.ReadSubtree();
        var root = XElement.Load(subtree);
        string type = root.Name.LocalName.ToLowerInvariant() switch
        {
            "movie" => "Movie",
            "tvshow" => "Series",
            "episodedetails" => "Episode",
            "musicvideo" => "MusicVideo",
            _ => ""
        };
        if (type == "") return null;

        string? Field(string key) => root.Element(key)?.Value.Trim();
        int? Number(string key) => int.TryParse(Field(key), NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? n : null;

        var ratings = root.Element("ratings")?.Elements("rating").ToList();
        var first = ratings?.FirstOrDefault(r => (string?)r.Attribute("default") is "true" or "1") ?? ratings?.FirstOrDefault();
        var value = first?.Element("value")?.Value ?? Field("rating");
        if (!double.TryParse((string?)first?.Attribute("max"), CultureInfo.InvariantCulture, out double max) || max <= 0)
            max = 10;
        double? score = double.TryParse(value, CultureInfo.InvariantCulture, out double rating) && rating > 0 && rating <= max
            ? rating / max * 10 : null;

        var people = root.Elements("director").Select(d => new Person { Name = d.Value.Trim(), Type = "Director" })
            .Concat(root.Elements("actor").Select(actor => new Person
            {
                Name = actor.Element("name")?.Value.Trim() ?? "",
                Role = actor.Element("role")?.Value.Trim(),
                Type = "Actor"
            })).Where(p => p.Name.Length > 0).Take(100).ToArray();

        int? minutes = Number("runtime");
        return new MediaItem
        {
            Id = path,
            Name = Field("title") ?? Path.GetFileNameWithoutExtension(path),
            OriginalTitle = Field("originaltitle"),
            Type = type,
            Overview = Field("plot") ?? Field("outline"),
            ProductionYear = Number("year"),
            CommunityRating = score,
            OfficialRating = Field("mpaa"),
            RunTimeTicks = minutes is > 0 and <= 1440 ? minutes * TimeSpan.TicksPerMinute : null,
            SeriesName = Field("showtitle"),
            ParentIndexNumber = Number("season"),
            IndexNumber = Number("episode"),
            Genres = root.Elements("genre").Select(g => g.Value.Trim()).Where(g => g.Length > 0).Distinct().Take(20).ToArray(),
            People = people
        };
    }
}
