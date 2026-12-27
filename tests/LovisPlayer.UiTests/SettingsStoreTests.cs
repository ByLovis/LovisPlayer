using System.Security.Cryptography;
using System.Text;
using LovisPlayer.Core;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

/// <summary>Only generated profiles and the current test process's DPAPI context are used.</summary>
internal static class SettingsStoreTests
{
    private const string FixtureSecret = "synthetic-test-secret";

    internal static async Task RunAsync()
    {
        var temp = Directory.CreateTempSubdirectory("LovisPlayer-settings-");
        try
        {
            string Fixture(string name) => temp.CreateSubdirectory(name).FullName;
            RoundTrip(Fixture("valid"));
            LegacyProfile(Fixture("legacy"));
            Recovery(temp);
            LockedRead(Fixture("busy"));
            WriteFailure(Fixture("write"));
            StaleWriter(Fixture("stale"));
            MissingProfile(Fixture("removed"));
            await ConcurrentWritersAsync(Fixture("competing"));
        }
        finally { temp.Delete(recursive: true); }
        Console.WriteLine("PASS  Settings protection, corrupt profiles, locked files, conflict handling and retries.");
    }

    private static LibrarySource Source() => new()
    {
        Kind = SourceKind.WebDav,
        Name = "Offline",
        Address = "https://fixture.invalid/dav/",
        Secret = FixtureSecret
    };

    private static PlayerServices Services(string folder) => new(folder, new HttpClient(new Offline()));
    private static string FileName(string folder) => Path.Combine(folder, "profile.bin");

    private static void RoundTrip(string folder)
    {
        var store = new SettingsStore(folder);
        var source = Source();
        store.Value.Sources.Add(source);
        store.Value.Record(new HistoryEntry { SourceId = source.Key, ItemId = "/video.mkv", Seconds = 42, Duration = 120 });
        store.Value.SkipRules["test"] = new(20, 10);
        store.Save();
        var encrypted = File.ReadAllBytes(FileName(folder));
        Check(encrypted.AsSpan().IndexOf(Encoding.UTF8.GetBytes(FixtureSecret)) < 0, "Plaintext credential saved.");
        var reopened = new SettingsStore(folder);
        Check(reopened.LoadWarning == null && reopened.Value.Sources.Single().Secret == FixtureSecret &&
            reopened.Value.History.Single().Seconds == 42 && reopened.Value.SkipRules["test"] == new SkipRule(20, 10),
            "Profile round trip failed.");
        reopened.Save();
        Check(encrypted.SequenceEqual(File.ReadAllBytes(FileName(folder))), "Unchanged profile was rewritten.");
    }

    private static void LegacyProfile(string folder)
    {
        const string legacy = """
            {"Player":{"Skip":1,"AlwaysOnTop":true},"Danmaku":{"ApiAddress":"https://first.invalid/token"},
             "PosterWidth":184,"ShowTitleArt":false}
            """;
        File.WriteAllBytes(FileName(folder), ProtectedData.Protect(Encoding.UTF8.GetBytes(legacy), null, DataProtectionScope.CurrentUser));
        var store = new SettingsStore(folder);
        Check(store.LoadWarning == null && store.Value is
        {
            Player.Skip: SkipMode.Delayed, Player.AlwaysOnTop: true,
            PosterWidth: 184, ShowTitleArt: false, Danmaku.ApiAddresses: ["https://first.invalid/token"]
        },
            "The previous countdown, source or presentation settings changed on upgrade.");
        string[] sources = ["https://first.invalid/token", $"https://other.invalid/{FixtureSecret}"];
        store.Value.Danmaku.ApiAddresses = sources;
        store.Save();
        var loaded = new SettingsStore(folder);
        Check(loaded.Value.Danmaku.ApiAddresses.SequenceEqual(sources) &&
            File.ReadAllBytes(FileName(folder)).AsSpan().IndexOf(Encoding.UTF8.GetBytes(FixtureSecret)) < 0,
            "Additional service credentials were exposed or not retained.");
        loaded.Value.Danmaku.ApiAddresses = [];
        loaded.Save();
        Check(new SettingsStore(folder).Value.Danmaku.ApiAddresses.Length == 0, "A removed service was restored from the old address.");
    }

    private static void Recovery(DirectoryInfo root)
    {
        string?[] payloads =
        [
            null, "not JSON", "null", """{"Sources":null}""", """{"Sources":[null]}""",
            """{"Sources":[{"Secret":null}]}""", """{"History":[null]}""", """{"SkipRules":{"test":null}}""",
            """{"Player":null}""", """{"Danmaku":null}""",
            """{"ActiveSourceId":"a","Sources":[{"Key":"a","UserId":"u","Secret":"test","Address":"bad"}]}""",
            """{"ActiveSourceId":"a","Sources":[{"Key":"a","Address":"https://fixture.invalid/"}]}"""
        ];
        for (int i = 0; i < payloads.Length; i++)
        {
            string folder = root.CreateSubdirectory("invalid-" + i).FullName;
            byte[] bytes = payloads[i] is string json
                ? ProtectedData.Protect(Encoding.UTF8.GetBytes(json), null, DataProtectionScope.CurrentUser)
                : [1, 2, 3, 4];
            File.WriteAllBytes(FileName(folder), bytes);
            using var services = Services(folder);
            Check(services.Store.LoadWarning != null && services.Settings.ActiveSource == null &&
                services.Settings.Sources.Count == 0 && services.Settings.History.Count == 0, "Invalid profile was accepted.");
            string backup = Directory.GetFiles(folder, "profile.bin.unreadable-*").Single();
            Check(bytes.SequenceEqual(File.ReadAllBytes(backup)) && bytes.SequenceEqual(File.ReadAllBytes(FileName(folder))),
                "Recovery changed or failed to preserve the original profile.");
            services.Settings.PosterWidth = 176;
            services.Save();
            Check(new SettingsStore(folder).Value.PosterWidth == 176 && bytes.SequenceEqual(File.ReadAllBytes(backup)),
                "Cannot save after a successful recovery.");
        }
    }

    private static void LockedRead(string folder)
    {
        var initial = new SettingsStore(folder);
        initial.Value.Sources.Add(Source());
        initial.Save();
        string path = FileName(folder);
        var bytes = File.ReadAllBytes(path);
        using var held = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var services = Services(folder);
        Check(services.Store.LoadWarning?.Contains("无法保存", StringComparison.Ordinal) == true,
            "A read lock must prevent default settings from being saved.");
        held.Dispose();
        services.Settings.PosterWidth = 201;
        services.Save();
        Check(bytes.SequenceEqual(File.ReadAllBytes(path)) && Directory.GetFiles(folder, "*.unreadable-*").Length == 0,
            "A temporarily unreadable profile was replaced or treated as corrupt.");
    }

    private static void WriteFailure(string folder)
    {
        using var services = Services(folder);
        var warnings = new List<string>();
        services.Notification += warnings.Add;
        services.Save();
        string path = FileName(folder);
        for (int i = 0; i < 2; i++)
        {
            var original = File.ReadAllBytes(path);
            services.Settings.PosterWidth = 171 + i;
            // Reading the disk version succeeds. The final rename must fail until this handle is released.
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                services.Save();
                services.Save();
            }
            Check(warnings.Count == i + 1 && original.SequenceEqual(File.ReadAllBytes(path)),
                "Repeated write errors overwrote the original profile or repeated a warning.");
            services.Save();
            Check(new SettingsStore(folder).Value.PosterWidth == 171 + i, "Saving did not recover after the lock was released.");
        }
        Check(Directory.GetFiles(folder).All(p => Path.GetFileName(p) is "profile.bin" or "profile.bin.lock"),
            "Temporary profile was not cleaned up.");
    }

    private static void StaleWriter(string folder)
    {
        var current = new SettingsStore(folder);
        current.Save();
        using var stale = Services(folder);
        var warnings = new List<string>();
        stale.Notification += warnings.Add;
        current.Value.Sources.Add(Source());
        current.Save();
        var bytes = File.ReadAllBytes(FileName(folder));
        stale.Settings.PosterWidth = 203;
        stale.Save();
        stale.Save();
        Check(warnings.Count == 1 && warnings[0].Contains("无法继续保存", StringComparison.Ordinal) &&
            !warnings[0].Contains(folder, StringComparison.Ordinal) && !warnings[0].Contains(FixtureSecret, StringComparison.Ordinal),
            "A save conflict did not produce one safe warning.");
        Check(bytes.SequenceEqual(File.ReadAllBytes(FileName(folder))) && new SettingsStore(folder).Value.Sources.Count == 1,
            "An older instance overwrote a newer profile.");
    }

    private static void MissingProfile(string folder)
    {
        var store = new SettingsStore(folder);
        store.Save();
        File.Delete(FileName(folder));
        store.Value.PosterWidth = 212;
        try
        {
            store.Save();
            throw new InvalidOperationException("A stale store recreated a deleted profile.");
        }
        catch (SettingsWriteException) { }
        Check(!File.Exists(FileName(folder)), "Deleted profile was recreated after a conflict.");
    }

    private static async Task ConcurrentWritersAsync(string folder)
    {
        var first = new SettingsStore(folder);
        var second = new SettingsStore(folder);
        first.Value.PosterWidth = 176;
        second.Value.PosterWidth = 213;
        static bool Write(SettingsStore store)
        {
            try { store.Save(); return true; }
            catch (IOException) { return false; }
        }
        var saved = await Task.WhenAll(Task.Run(() => Write(first)), Task.Run(() => Write(second)));
        Check(saved.Count(ok => ok) == 1 && new SettingsStore(folder).Value.PosterWidth == (saved[0] ? 176 : 213),
            "Concurrent first writes did not preserve a single winner.");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private sealed class Offline : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unplanned network call in settings tests.");
    }
}
