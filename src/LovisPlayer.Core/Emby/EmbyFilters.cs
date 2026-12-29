using System.Text.Json;

namespace LovisPlayer.Core;

public sealed record LibraryGenre(string Name, string? Id);
public sealed record LibraryFilters(IReadOnlyList<LibraryGenre> Genres, IReadOnlyList<int> Years);

public sealed partial class EmbyClient
{
    private readonly Dictionary<(string? Parent, string? Types), (long Until, LibraryFilters Values)> _filters = [];

    public async Task<LibraryFilters> FiltersAsync(LibraryQuery query, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_fn != null) return new([], []);
        var key = (query.Parent, query.Types);
        lock (_filters)
        {
            if (_filters.TryGetValue(key, out var hit) && hit.Until > Environment.TickCount64) return hit.Values;
        }

        string parameters = Endpoints.Query(("UserId", Server.UserId), ("ParentId", query.Parent),
            ("IncludeItemTypes", query.Types ?? AllTypes), ("Recursive", "true"), ("EnableImages", "false"),
            ("EnableUserData", "false"), ("EnableTotalRecordCount", "false"));
        async Task<JsonElement> Load(string path)
        {
            try { return await GetAsync<JsonElement>(path + "?" + parameters, ct).ConfigureAwait(false); }
            catch (ServiceException ex) when (!ex.Unauthorized) { return default; }
            catch (JsonException) { return default; }
        }
        // Modern Emby exposes each dimension separately. Older builds use one combined response.
        var genreTask = Load("Genres");
        var yearTask = Load("Years");
        await Task.WhenAll(genreTask, yearTask).ConfigureAwait(false);
        var genreItems = Values(await genreTask, "Items").ToList();
        var yearItems = Values(await yearTask, "Items").ToList();
        if (genreItems.Count == 0 || yearItems.Count == 0)
        {
            var fallback = await Load("Items/Filters").ConfigureAwait(false);
            if (genreItems.Count == 0) genreItems = Values(fallback, "Genres").ToList();
            if (yearItems.Count == 0) yearItems = Values(fallback, "Years").ToList();
        }
        var genres = genreItems.Where(x => x.Name.Length is > 0 and < 160 && !x.Name.Contains('|'))
            .DistinctBy(x => x.Name, StringComparer.OrdinalIgnoreCase).OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var years = yearItems.Select(x => int.TryParse(x.Name, out int y) ? y : 0)
            .Where(x => x is > 0 and <= 9999).Distinct().OrderDescending().ToArray();
        var filters = new LibraryFilters(genres, years);
        lock (_filters)
        {
            if (_filters.Count >= 32) _filters.Clear();
            _filters[key] = (Environment.TickCount64 + 300_000, filters);
        }
        return filters;
    }

    private static bool Field(JsonElement parent, string name, out JsonElement value)
    {
        if (parent.TryGetProperty(name, out value)) return true;
        foreach (var property in parent.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            value = property.Value;
            return true;
        }
        return false;
    }

    // Facets may be strings, numbers or { Name, Id } objects.
    private static IEnumerable<LibraryGenre> Values(JsonElement data, string name)
    {
        if (data.ValueKind == JsonValueKind.Object && Field(data, name, out var field)) data = field;
        if (data.ValueKind != JsonValueKind.Array) yield break;
        foreach (var entry in data.EnumerateArray().Take(1200))
        {
            if (entry.ValueKind is JsonValueKind.String or JsonValueKind.Number) yield return new(entry.ToString().Trim(), null);
            else if (entry.ValueKind == JsonValueKind.Object && Field(entry, "Name", out var value))
            {
                string? id = Field(entry, "Id", out var identifier) ? identifier.ToString() : null;
                yield return new(value.ToString().Trim(), string.IsNullOrWhiteSpace(id) ? null : id);
            }
        }
    }
}
