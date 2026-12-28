using System.Text;
using LovisPlayer.Desktop.Services;
using LovisPlayer.Playback;

namespace LovisPlayer.UiTests;

internal static class CaptionCacheTests
{
    public static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("LovisPlayer-caption-cache-");
        try
        {
            using var app = new PlayerServices(root.FullName, new HttpClient(new LibraryHandler()));
            string clip = Path.Combine(root.FullName, "本地片源.mkv");
            File.WriteAllBytes(clip, [1, 2]);
            await using var local = new MediaSession(app, PlayItem.Direct(clip));
            await local.PrepareAsync(default);
            var audio = new PlaybackTrack(1, "audio", "Original", "en", "aac", true, false, 1);
            Task<CaptionCache?> Open(MediaSession source, PlaybackTrack? track = null, int model = 0, string language = "") =>
                CaptionCache.CreateAsync(root.FullName, source, track ?? audio, CaptionModels.All[model], language, default);
            var first = await Open(local) ?? throw new InvalidOperationException("Local cache unavailable.");
            var speech = new SpeechLine(1, 2, "Offline speech cache fixture");
            await first.WriteAsync(0, [speech], default);
            string folder = Path.Combine(root.FullName, "speech-cache");
            string path = Directory.GetFiles(folder).Single();
            var bytes = File.ReadAllBytes(path);
            if (Encoding.UTF8.GetString(bytes).Contains(speech.Text, StringComparison.Ordinal) ||
                Path.GetFileName(path).Contains("本地片源", StringComparison.Ordinal))
                throw new InvalidOperationException("Speech cache exposed a file name or plaintext dialogue.");
            if (await (await Open(local))!.ReadAsync(0, default) is not [var line] || line != speech ||
                await first.ReadAsync(1, default) != null)
                throw new InvalidOperationException("Speech cache window did not survive reopening.");
            await first.WriteAsync(1, [], default);
            if (await first.ReadAsync(1, default) is not [])
                throw new InvalidOperationException("Silence was not cached.");
            string second = Directory.GetFiles(folder).Single(f => f != path);
            File.Copy(path, second, overwrite: true);
            if (await first.ReadAsync(1, default) != null)
                throw new InvalidOperationException("A substituted speech window was accepted.");
            File.WriteAllBytes(second, [0, 1, 2]);
            if (await first.ReadAsync(1, default) != null)
                throw new InvalidOperationException("A damaged speech window was accepted.");
            await first.WriteAsync(1, [speech], default);
            if (await first.ReadAsync(1, default) != null)
                throw new InvalidOperationException("Out-of-window speech was cached.");
            if (await (await Open(local, model: 1))!.ReadAsync(0, default) != null ||
                await (await Open(local, language: "en"))!.ReadAsync(0, default) != null ||
                await (await Open(local, audio with { FfmpegIndex = 2 }))!.ReadAsync(0, default) != null ||
                await Open(local, audio with { External = true }) != null)
                throw new InvalidOperationException("Speech crossed models, languages or tracks.");
            File.AppendAllText(clip, "updated");
            if (await (await Open(local))!.ReadAsync(0, default) != null)
                throw new InvalidOperationException("Speech for a changed file was reused.");

            await using var stream = new MediaSession(app, PlayItem.Direct("https://example.invalid/stream.m3u8"));
            await stream.PrepareAsync(default);
            if (await Open(stream) != null) throw new InvalidOperationException("A stream acquired a persistent cache.");
            var item = new PlayItem("Test", "Movie-1", LibraryHandler.CreateSource());
            async Task<CaptionCache> ForMovie(PlayItem movie)
            {
                await using var session = new MediaSession(app, movie);
                await session.PrepareAsync(default);
                return await Open(session) ?? throw new InvalidOperationException("Mock movie cache unavailable.");
            }
            await (await ForMovie(item)).WriteAsync(0, [speech], default);
            if (await (await ForMovie(item)).ReadAsync(0, default) is not [_] ||
                await (await ForMovie(item with { Version = "alternate" })).ReadAsync(0, default) != null ||
                await (await ForMovie(item with { Source = LibraryHandler.CreateSource() })).ReadAsync(0, default) != null)
                throw new InvalidOperationException("Emby cache should follow the account and version, independent of relay ports.");
        }
        finally { root.Delete(recursive: true); }
        Console.WriteLine("PASS  Protected speech windows, silence, corruption, file changes and Emby account isolation.");
    }
}
