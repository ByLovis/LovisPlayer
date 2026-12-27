using LovisPlayer.Core;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

internal static class SourceEditTests
{
    internal static void Run()
    {
        const string account = "Reader";
        var dav = new LibrarySource
        {
            Kind = SourceKind.WebDav,
            Address = "https://nas.invalid/Movies/",
            UserName = account,
            Secret = "sample"
        };
        bool CanUse(string address, string user = account) => SourceEdit.CanReuseSecret(dav, address, user);
        bool Same(string address, string user = account) => SourceEdit.SameLibrary(dav, address, "/", user);

        foreach (var address in new[] { dav.Address, "nas.invalid/Movies", "https://NAS.invalid:443/Movies/",
                     "  \"https://nas.invalid/Movies/\" " })
            Check(CanUse(address, " Reader ") && Same(address, " Reader "), "Equivalent HTTPS address or default port.");
        foreach (var address in new[] { "https://nas.invalid/movies", "https://nas.invalid/Other/" })
            Check(CanUse(address) && !Same(address), "A new directory keeps origin credentials but not history.");
        foreach (var address in new[] { "https://nas.invalid.example/Movies", "https://another.invalid/Movies",
                     "https://nas.invalid:444/Movies", "http://nas.invalid:443/Movies", "https://guest@nas.invalid/Movies",
                     "ftp://nas.invalid/Movies", "https://nas.invalid/Movies?other", "https://nas.invalid/Movies#other",
                     "https://nas.invalid:99999/Movies", "https://", "" })
            Check(!CanUse(address) && !Same(address), "Cross-origin or invalid edit accepted.");
        foreach (var user in new[] { "reader", "Other", "" })
            Check(!CanUse(dav.Address, user) && !Same(dav.Address, user), "Changed WebDAV account.");

        var gateway = new LibrarySource
        {
            Kind = SourceKind.OpenList,
            Address = "http://gateway.invalid/openlist/",
            Root = "/影库/A",
            Secret = "sample"
        };
        const string alternate = "http://GATEWAY.invalid:80/openlist";
        Check(SourceEdit.CanReuseSecret(gateway, alternate, "") && SourceEdit.SameLibrary(gateway, alternate, " 影库/A/ ", ""),
            "Equivalent gateway address and start directory.");
        Check(!SourceEdit.SameLibrary(gateway, alternate, "/影库/a", "") &&
            !SourceEdit.CanReuseSecret(gateway, "https://gateway.invalid/openlist/", ""), "Gateway root or scheme changed.");
        gateway.Secret = "";
        Check(!SourceEdit.CanReuseSecret(gateway, alternate, "") && !SourceEdit.CanReuseSecret(null, alternate, ""),
            "Missing credential or previous source.");
        var invalid = new LibrarySource { Kind = SourceKind.WebDav, Address = "nas.invalid/Movies", Secret = "sample" };
        Check(!SourceEdit.CanReuseSecret(invalid, dav.Address, ""), "Malformed saved address supplied credentials.");
        foreach (var kind in new[] { SourceKind.Emby, SourceKind.Playlist, SourceKind.Folder })
            Check(!SourceEdit.CanReuseSecret(new LibrarySource { Kind = kind, Address = dav.Address, Secret = "sample" },
                dav.Address, ""), "Unsupported source reused credentials.");

        foreach (var (original, equivalent, kind) in new[]
        {
            (@"D:\Movies\", "d:/MOVIES", SourceKind.Folder),
            (@"\\server.invalid\Video", @"\\SERVER.invalid\video\", SourceKind.Folder),
            (@"D:\Movies\list.m3u8", @"d:\MOVIES\LIST.M3U8", SourceKind.Playlist)
        })
        {
            var source = new LibrarySource { Kind = kind, Address = original };
            Check(SourceEdit.SameLibrary(source, equivalent, "/", "") &&
                !SourceEdit.SameLibrary(source, equivalent + "2", "/", ""), "Windows path comparison.");
        }
        var playlist = new LibrarySource { Kind = SourceKind.Playlist, Address = "https://tv.invalid/Live.m3u?channel=A" };
        Check(SourceEdit.SameLibrary(playlist, "https://TV.invalid:443/Live.m3u?channel=A", "/", "") &&
            !SourceEdit.SameLibrary(playlist, "https://tv.invalid/live.m3u?channel=A", "/", "") &&
            !SourceEdit.SameLibrary(playlist, "https://tv.invalid/Live.m3u?channel=a", "/", ""), "Subscription URL identity.");
        Console.WriteLine("PASS  Source identity, account changes and saved credential scope.");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
