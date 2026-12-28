using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using LovisPlayer.Core;
using LovisPlayer.Desktop.Services;
using LovisPlayer.Playback;

namespace LovisPlayer.UiTests;

internal static class CaptionTranslationTests
{
    private sealed class Fixture : HttpMessageHandler
    {
        public readonly ConcurrentQueue<JsonElement> Requests = new();
        public volatile bool Block, Reject;
        public int Cancelled;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string body = await request.Content!.ReadAsStringAsync(ct);
            if (request.RequestUri?.AbsoluteUri != "https://speech.invalid/v1/chat/completions" ||
                request.Headers.Authorization?.Parameter != "fixture-key" ||
                new[] { "fixture-key", "private-movie", "speech-cache", "LovisPlayer-" }.Any(body.Contains))
                throw new InvalidOperationException("Unexpected destination, credentials or media metadata.");

            using var envelope = JsonDocument.Parse(body);
            using var prompt = JsonDocument.Parse(envelope.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
            var input = prompt.RootElement.Clone();
            if (input.GetProperty("background").ValueKind != JsonValueKind.Null)
                throw new InvalidOperationException("An unrelated background was sent with the transcript.");
            bool block = Block;
            Requests.Enqueue(input);
            if (block)
            {
                try { await Task.Delay(Timeout.Infinite, ct); }
                finally { Interlocked.Increment(ref Cancelled); }
            }
            if (Reject) return new(HttpStatusCode.Unauthorized) { Content = new StringContent("fixture-key") };
            var translations = input.GetProperty("cues").EnumerateArray().Select(cue =>
                new { id = cue.GetProperty("id").GetInt32(), text = "Translated " + cue.GetProperty("text").GetString() });
            var terms = new[] { new { source = "Alice", target = "Alice" } };
            string content = JsonSerializer.Serialize(new { translations, terms });
            return new() { Content = JsonContent.Create(new { choices = new[] { new { message = new { content } } } }) };
        }
    }

    private static async Task UntilAsync(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        while (!ready()) await Task.Delay(10, timeout.Token);
    }

    public static async Task RunAsync()
    {
        var handler = new Fixture();
        using var client = new HttpClient(handler);
        var translator = new SubtitleTranslator(client);
        var options = new SubtitleTranslationOptions { Endpoint = "https://speech.invalid", ApiKey = "fixture-key" };
        var failures = new List<string>();
        void Status(string text, bool failed)
        {
            if (failed) failures.Add(text);
        }

        var root = Directory.CreateTempSubdirectory("LovisPlayer-speech-translation-");
        try
        {
            using var app = new PlayerServices(root.FullName, new HttpClient(new LibraryHandler()));
            string path = Path.Combine(root.FullName, "private-movie.mkv");
            File.WriteAllBytes(path, [1, 2]);
            await using var media = new MediaSession(app, PlayItem.Direct(path));
            await media.PrepareAsync(default);
            var audio = new PlaybackTrack(1, "audio", "Original", "en", "aac", true, false, 1);
            var cache = await CaptionCache.CreateAsync(root.FullName, media, audio, CaptionModels.All[0], "", default)
                ?? throw new InvalidOperationException("Missing speech cache.");
            SpeechLine[] first = [new(0, 1, "Alice"), new(1, 3, "museum")];
            SpeechLine[] ahead = [new(24, 25, "Alice")];
            SpeechLine[]? Window(int index) => index switch
            {
                0 => first,
                1 => [],
                2 => ahead,
                3 => [new(36, 37, "too far")],
                _ => null
            };
            await cache.WriteAsync(0, first, default);
            using (var captions = new CaptionTranslation(translator, options, "zh-CN", Status, default))
            {
                await UntilAsync(() =>
                {
                    captions.Update(0, Window, cache);
                    return captions.Lookup(ahead[0]) != null;
                });
                captions.Pause();
                for (int i = 0; i < 20; i++) captions.Update(0, Window, cache);
                var calls = handler.Requests.ToArray();
                if (calls.Length != 2 || calls[0].GetProperty("cues").GetArrayLength() != 2 ||
                    calls[1].GetProperty("glossary").GetProperty("Alice").GetString() != "Alice" ||
                    captions.Lookup(first[1]) != "Translated museum" || captions.Lookup(first[1] with { Start = .1 }) != null)
                    throw new InvalidOperationException("Speech batching, prefetch bounds, glossary or timestamp identity.");
            }
            if ((await cache.ReadAsync(0, default))?[1] != first[1] ||
                Directory.GetFiles(Path.Combine(root.FullName, "speech-cache")).Any(file =>
                    Encoding.UTF8.GetString(File.ReadAllBytes(file)).Contains("museum")))
                throw new InvalidOperationException("Speech translation exposed or overwrote the transcript.");

            async Task ReadAsync(string language, int expected)
            {
                using var captions = new CaptionTranslation(translator, options, language, Status, default);
                captions.Update(0, Window, cache);
                await UntilAsync(() => captions.Lookup(first[1]) != null);
                if (handler.Requests.Count != expected || captions.Lookup(first[1]) != "Translated " + first[1].Text)
                    throw new InvalidOperationException("Protected translation cache identity.");
            }
            await ReadAsync("zh-CN", 2);
            await ReadAsync("ja", 3);
            first = [first[0], first[1] with { Text = "changed transcript" }];
            await ReadAsync("zh-CN", 4);

            handler.Block = true;
            using var life = new CancellationTokenSource();
            using var live = new CaptionTranslation(translator, options, "zh-CN", Status, life.Token);
            live.Listen("obsolete");
            await UntilAsync(() => handler.Requests.Count == 5);
            handler.Block = false;
            for (int i = 0; i < 10; i++) live.Listen("new");
            await UntilAsync(() => handler.Cancelled == 1 && live.LiveText == "Translated new");
            live.Listen(null);
            if (live.LiveText != null || handler.Requests.Count != 6 || failures.Count != 0)
                throw new InvalidOperationException("Live speech was repeated or survived expiry.");
            handler.Block = true;
            live.Listen("new");
            await UntilAsync(() => handler.Requests.Count == 7);
            life.Cancel();
            await UntilAsync(() => handler.Cancelled == 2);
            live.Listen("late");
            if (live.LiveText != null || handler.Requests.Count != 7 || failures.Count != 0)
                throw new InvalidOperationException("Live speech was published after cancellation.");

            handler.Block = false;
            handler.Reject = true;
            using var failed = new CaptionTranslation(translator, options, "zh-CN", Status, default);
            failed.Update(0, Window, null);
            await UntilAsync(() => failures.Count != 0);
            for (int i = 0; i < 20; i++) failed.Update(0, Window, null);
            if (handler.Requests.Count != 8 || failures.Count != 1 || failures[0].Contains("fixture-key") ||
                failed.Lookup(first[0]) != null)
                throw new InvalidOperationException("Repeated failed requests or leaked service response.");

            // A provider slower than every utterance must not receive requests forever.
            handler.Reject = false;
            handler.Block = true;
            using var slow = new CaptionTranslation(translator, options, "zh-CN", Status, default);
            for (int i = 0; i < 3; i++)
            {
                slow.Listen($"slow {i}");
                int expected = 9 + i;
                await UntilAsync(() => handler.Requests.Count == expected);
            }
            slow.Listen("superseded");
            slow.Listen("never dispatched");
            await UntilAsync(() => handler.Cancelled == 5);
            if (handler.Requests.Count != 11 || failures.Count != 2 || slow.LiveText != null)
                throw new InvalidOperationException("Continually superseded live requests did not stop.");
        }
        finally { root.Delete(recursive: true); }
        Console.WriteLine("PASS  Recognized speech translation, scoped cache, bounded prefetch, live replacement, cancellation and failure.");
    }
}
