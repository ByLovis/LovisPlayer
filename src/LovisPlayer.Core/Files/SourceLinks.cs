namespace LovisPlayer.Core;

/// <summary>Redirects and playlist entries may point at a CDN. Only the server that issued a credential may receive it.</summary>
internal static class SourceLinks
{
    public static void CheckRedirect(Uri current, Uri next, Uri original, IReadOnlyDictionary<string, string> headers)
    {
        if (!Endpoints.IsWeb(next) || next.UserInfo.Length > 0 || current.Scheme == "https" && next.Scheme != "https")
            throw new InvalidDataException("播放链接或重定向不安全。");
        if (!Endpoints.SameOrigin(original, next) && ContainsCredentials(next, headers))
            throw new InvalidDataException("外部链接中出现了原服务器的访问凭据。");
    }

    /// <summary>Prefer Emby's header authentication without reserializing other signed query parameters.</summary>
    public static Uri WithoutEmbyToken(Uri target, IReadOnlyDictionary<string, string> headers)
    {
        if (target.Query.Length < 2 || !headers.TryGetValue("X-Emby-Token", out var token)) return target;
        string[] pairs = target.Query[1..].Split('&');
        var retained = new List<string>(pairs.Length);
        foreach (string pair in pairs)
        {
            int equals = pair.IndexOf('=');
            string key = Uri.UnescapeDataString(equals >= 0 ? pair[..equals] : pair).ToLowerInvariant();
            if (key is "api_key" or "x-emby-token" or "x-mediabrowser-token") continue;
            if (key is "token" or "access_token" && equals >= 0 &&
                Uri.UnescapeDataString(pair[(equals + 1)..]) == token) continue;
            retained.Add(pair);
        }
        if (retained.Count == pairs.Length) return target;
        string query = retained.Count == 0 ? "" : "?" + string.Join('&', retained);
        return new Uri(target.GetLeftPart(UriPartial.Path) + query + target.Fragment, UriKind.Absolute);
    }

    public static bool ContainsCredentials(Uri target, IReadOnlyDictionary<string, string> headers)
    {
        foreach (var (name, value) in headers)
        {
            string? token = name.ToLowerInvariant() switch
            {
                "x-emby-token" or "x-mediabrowser-token" => value,
                "authorization" => value[(value.IndexOf(' ') + 1)..],
                _ => null
            };
            if (ContainsToken(target, token)) return true;
        }
        return false;
    }

    // A gateway can copy the incoming credential into the redirect URL. Stripping the HTTP
    // Authorization header alone would not prevent that value going to a different origin.
    public static bool ContainsToken(Uri target, string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return false;
        token = token.Trim();
        if (token.Length >= 12)
            return Uri.UnescapeDataString(target.PathAndQuery).Contains(token, StringComparison.Ordinal);
        // Avoid matching an unrelated path or the prefix of another signed value for short tokens.
        foreach (var item in target.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            if (Uri.UnescapeDataString(item[(item.IndexOf('=') + 1)..]) == token) return true;
        return false;
    }
}
