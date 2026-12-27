namespace LovisPlayer.Desktop.Services;

internal static class SourceEdit
{
    public static bool CanReuseSecret(LibrarySource? previous, string address, string user)
    {
        if (previous is not { Kind: SourceKind.WebDav or SourceKind.OpenList, Secret.Length: > 0 } ||
            previous.UserName != user.Trim() || !Uri.TryCreate(previous.Address, UriKind.Absolute, out var saved) ||
            !Endpoints.IsWeb(saved)) return false;
        return TryDirectory(previous.Address, out var old) && TryDirectory(address, out var next) &&
            Endpoints.SameOrigin(old, next);
    }

    // Credentials are scoped to an origin and account. History, artwork and skip rules belong
    // to a particular directory or subscription, so changing the path must give it a new key.
    public static bool SameLibrary(LibrarySource old, string address, string root, string user)
    {
        if (old.UserName != user.Trim() || old.Root.Trim().Trim('/') != root.Trim().Trim('/')) return false;
        string next = address.Trim().Trim('"');
        if (old.Kind is SourceKind.WebDav or SourceKind.OpenList)
            return TryDirectory(old.Address, out var before) && TryDirectory(next, out var after) &&
                Endpoints.SameOrigin(before, after) && before.AbsolutePath == after.AbsolutePath;

        if (old.Kind is not (SourceKind.Folder or SourceKind.Playlist)) return false;
        if (Path.IsPathFullyQualified(old.Address) && Path.IsPathFullyQualified(next))
        {
            // Avoid filesystem lookups, particularly for disconnected shares.
            return string.Equals(old.Address.Replace('/', '\\').TrimEnd('\\'), next.Replace('/', '\\').TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase);
        }
        return old.Kind == SourceKind.Playlist &&
            Uri.TryCreate(old.Address, UriKind.Absolute, out var first) && Endpoints.IsWeb(first) &&
            Uri.TryCreate(next, UriKind.Absolute, out var second) && Endpoints.IsWeb(second) &&
            first.UserInfo == "" && second.UserInfo == "" && Endpoints.SameOrigin(first, second) &&
            first.PathAndQuery == second.PathAndQuery && first.Fragment == second.Fragment;
    }

    private static bool TryDirectory(string address, out Uri directory)
    {
        directory = null!;
        if (string.IsNullOrWhiteSpace(address) || address.AsSpan().ContainsAny('\\', '?', '#') ||
            address.Any(char.IsControl)) return false;
        try
        {
            directory = Endpoints.Normalize(address.Trim().Trim('"'));
            return true;
        }
        catch (Exception e) when (e is ArgumentException or UriFormatException) { return false; }
    }
}
