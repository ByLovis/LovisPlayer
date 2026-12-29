using LovisPlayer.Tests;

try
{
    switch (args)
    {
        case ["--update-download"]:
            await UpdatePackageTests.CheckLiveAsync();
            break;
        case ["--translation-live"]:
            await EngineTests.LiveTranslationAsync();
            break;
        case ["--translation"]:
            await EngineTests.VerifyTranslationAsync();
            break;
        case ["--danmu-season-live"]:
            await DanmuLiveTests.VerifySeasonAsync();
            break;
        case ["--danmu-live"]:
            await DanmuLiveTests.RunAsync();
            break;
        case ["--caption-audio"]:
            await CaptionAudioTests.RunAsync();
            break;
        case ["--live", var server]:
            await LiveTests.RunAsync(server);
            break;
        case ["--live-play", var server]:
            await LiveTests.RunAsync(server, true);
            break;
        case ["--live-preload", var server]:
            await LiveTests.PreloadAsync(server);
            break;
        case ["--playback-probe", var fixtures]:
            await EngineTests.RunGraphicsAsync(fixtures);
            break;
        case ["--playback-endurance", var fixtures]:
            await EngineTests.RunEnduranceAsync(fixtures);
            break;
        case []:
            await FnTvTests.RunAsync();
            Console.WriteLine("PASS  FnTV LAN login, library, playback and progress");
            await GitHubReleaseTests.RunAsync();
            await UpdatePackageTests.RunAsync();
            Console.WriteLine("PASS  GitHub release headers, stable versions, HTTP status, bounded responses and cancellation.");
            await EngineTests.VerifyTranslationAsync();
            await EmbyTests.RunAsync();
            Console.WriteLine("PASS  Emby login, browsing, metadata, source selection and progress.");
            await TimelineTests.RunAsync();
            Console.WriteLine("PASS  Danmaku scheduling, parsing and intro/credits rules.");
            await LibraryTests.RunAsync();
            Console.WriteLine("PASS  Files, playlists, disc catalog, WebDAV, OpenList and sidecars.");
            await RelayTests.RunAsync();
            Console.WriteLine("PASS  Relay, byte ranges, redirects, HLS manifests and shutdown.");
            await CaptionAudioTests.RunAsync();
            await EngineTests.RunAsync();
            Console.WriteLine("All offline checks passed.");
            break;
        default:
            Console.Error.WriteLine("Usage: LovisPlayer.Tests [--update-download | --caption-audio | --translation | --translation-live | --danmu-live | --danmu-season-live | --live <https-origin> | --live-play <https-origin> | --live-preload <https-origin> | --playback-probe <directory> | --playback-endurance <directory>]");
            return 2;
    }
    return 0;
}
catch (Exception e)
{
    if (args is ["--translation-live"])
        Console.Error.WriteLine(e is LovisPlayer.Core.ServiceException ? e.Message : $"Translation probe failed: {e.GetType().Name}");
    else if (args is ["--live-preload", _])
        Console.Error.WriteLine($"Read-only preload probe failed: {e.GetType().Name}");
    else if (args is ["--danmu-live" or "--danmu-season-live"])
    {
        var status = e is LovisPlayer.Core.ServiceException { Status: { } code } ? $" HTTP {(int)code}" : "";
        Console.Error.WriteLine($"danmu_api probe failed: {e.GetType().Name}{status}");
    }
    else if (args.FirstOrDefault()?.StartsWith("--live", StringComparison.Ordinal) == true)
    {
        Console.Error.WriteLine(e is LovisPlayer.Core.ServiceException or LovisPlayer.Playback.MpvException ? e.Message : e.GetType().Name);
        Console.Error.WriteLine(e.StackTrace);
    }
    else Console.Error.WriteLine(e);
    return 1;
}
