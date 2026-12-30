using System.Net;
using System.Text.Json;
using LovisPlayer.Core;
using LovisPlayer.Playback;

namespace LovisPlayer.Tests;

internal static partial class EngineTests
{
    internal static async Task LiveTranslationAsync()
    {
        if (!SubtitleTranslationOptions.HasOpenAiKey)
        {
            Console.WriteLine("SKIP  OPENAI_API_KEY is not available.");
            return;
        }
        using var client = Endpoints.Client(TimeSpan.FromSeconds(90));
        var input = new SubtitleCue[] { new(0, 1200, "I left the blue notebook at the station."), new(1350, 3000, "Could you bring it back?") };
        var translation = await new SubtitleTranslator(client).TranslateAsync(new() { Endpoint = SubtitleTranslationOptions.OpenAiBase },
            "zh-CN", input, null, null, CancellationToken.None);
        Check(translation.Lines.All(l => l.Any(c => c is >= '\u4e00' and <= '\u9fff')), "no translated Chinese dialogue");
        Console.WriteLine("PASS  OpenAI translated two synthetic lines.");
    }

    internal static async Task VerifyTranslationAsync()
    {
        await VerifyTranslationEndpointsAsync();
        await VerifyModelAsync();
        using var sample = new TestMedia();
        await File.WriteAllTextAsync(sample.Subtitles, """
            1
            00:00:00,100 --> 00:00:06,000
            <i>Look up.</i>

            2
            00:00:07,120 --> 00:00:09,700
            - One star.
            - Two.

            """);
        var ct = CancellationToken.None;
        var cues = await SubtitleReader.ReadFileAsync(sample.Subtitles, 1, ct).WaitAsync(Limit);
        Check(cues is [{ Text: "Look up.", StartMs: 100 }, { StartMs: 7120 }] && cues[1].Text.Contains("Two."),
            "complete subtitle timeline including formatting removal");
        string[] lines = ["抬头看。", "一颗星。\n两颗。"];
        string attack = MpvPlayer.TranslationAss(cues, [@"{\pos(1,2)}\N", "a\nDialogue: 1,0:00:00"]);
        Check(!attack.Contains(@"\pos") && attack.Split('\n').Count(l => l.StartsWith("Dialogue:")) == 2,
            "model output injected ASS commands");
        string overlap = MpvPlayer.TranslationAss([new(150, 2305, "The station"), new(1080, 3600, "Will you come back?")],
            ["车站", "你会回来吗？"]);
        Check(overlap.Split('\n').Count(line => line.StartsWith("Dialogue:")) == 3 &&
            overlap.Contains("0:00:01.08,0:00:02.31") && overlap.Contains(@"车站\N你会回来吗？\N{\rSource}The station\NWill you come back?"),
            "overlapping translations must share one layout above all source lines");
        var preview = MpvPlayer.TranslationAss([new(0, 1000, "First"), new(1500, 2500, "Second")],
            ["\n第一句\n\n", ""], partial: true).Split('\n').Where(l => l.StartsWith("Dialogue:")).Select(l => l.TrimEnd()).ToArray();
        Check(preview.Length == 2 && preview[0].EndsWith(@"第一句\N{\rSource}First") &&
            preview[1].EndsWith(",,Second") && !preview[1].Contains(@"\N"),
            "an untranslated cue must have exactly one visible row and no spacer");
        await Expect<InvalidDataException>(() => Task.Run(() => MpvPlayer.TranslationAss(cues, [lines[0], ""])));
        await using var engine = new MpvPlayer(0, new() { PlainTextAss = true, SecondarySubtitlePosition = 21 });
        await engine.LoadAsync(sample.Video, 2).WaitAsync(Limit);
        await engine.SetAsync("pause", "yes");
        await engine.CommandAsync("sub-add", sample.Subtitles, "select", "Source", "eng");
        await engine.CommandAsync("sub-add", sample.Subtitles, "auto", "Other", "de");
        await engine.SetAsync("secondary-sid", "2");
        await Until(() => engine.Snapshot is { Started: true, Paused: true } state &&
            state.Tracks.Any(t => t.Secondary && t.Title == "Other"));
        var before = engine.Snapshot;
        long load = before.LoadId;
        string? sourcePosition = await engine.GetAsync("sub-pos");
        string? secondaryStyle = await engine.GetAsync("secondary-sub-ass-override");
        async Task CheckPairAsync(string target)
        {
            var tracks = engine.Snapshot.Tracks;
            Check(tracks.Count(t => t.Type == "sub" && t.Selected) == 2 &&
                tracks.Any(t => t is
                {
                    Type: "sub", Id: 1, Title: "Source", External: true, Selected: true,
                    Secondary: false, Translated: false
                }) && await engine.GetAsync("sid") == "1" &&
                int.TryParse(await engine.GetAsync("secondary-sid"), out int secondary) &&
                tracks.Any(t => t.Id == secondary && t is { Type: "sub", Selected: true, Secondary: true, Translated: true }),
                "translation must leave the original decoder selected and replace only the secondary subtitle");
            Check(await engine.GetAsync("sub-visibility") == "no" && await engine.GetAsync("secondary-sub-visibility") == "yes" &&
                (await engine.GetAsync("secondary-sub-text"))?.ReplaceLineEndings("\n") == target + "\nLook up.",
                "the secondary track must display both lines once, with the translation above the source");
            Check(sourcePosition != null && await engine.GetAsync("sub-pos") == sourcePosition &&
                await engine.GetAsync("sub-ass-override") == "strip",
                "installing a bilingual subtitle must preserve the source position and style");
        }
        var original = await engine.ReadExternalSubtitlesAsync(load, 1, ct);
        Check(original.SequenceEqual(cues), "external subtitle lines differ from isolated reader");
        await engine.ApplyTranslationAsync(load, 1, cues, lines, "zh-CN", ct).WaitAsync(Limit);
        await CheckPairAsync(lines[0]);
        Check((await engine.ReadExternalSubtitlesAsync(load, 1, ct)).SequenceEqual(cues), "refresh read its own translation");
        await engine.ApplyTranslationAsync(load, 1, cues, ["看上面。", lines[1]], "zh-CN", ct).WaitAsync(Limit);
        await CheckPairAsync("看上面。");
        Check(engine.Snapshot.Tracks.Count(t => t.Type == "sub") == 3 && engine.Snapshot.Paused &&
            engine.Snapshot.Position == before.Position && before.RestartCount == engine.Snapshot.RestartCount,
            "refresh created duplicate tracks, resumed or sought playback");
        await Expect<OperationCanceledException>(() => engine.ApplyTranslationAsync(load + 1, 1, cues, lines, "zh-CN", ct));
        await engine.ClearTranslationAsync(load);
        Check(engine.Snapshot.Tracks.Count(t => t.Type == "sub") == 2 && await engine.GetAsync("sid") == "1" &&
            await engine.GetAsync("sub-visibility") == "yes" &&
            await engine.GetAsync("secondary-sid") == "2" && await engine.GetAsync("secondary-sub-visibility") == "yes" &&
            await engine.GetAsync("sub-ass-override") == "strip" &&
            await engine.GetAsync("secondary-sub-ass-override") == secondaryStyle &&
            await engine.GetAsync("sub-ass-force-margins") == "no" && await engine.GetAsync("sub-ass-scale-with-window") == "no" &&
            await engine.GetAsync("secondary-sub-pos") == "21.000000", "restoring original lanes and text style");
        await engine.ApplyTranslationAsync(load, 1, cues, lines, "zh-CN", ct);
        await engine.LoadAsync(sample.Video, 1).WaitAsync(Limit);
        Check(!engine.Snapshot.Tracks.Any(t => t.Translated) && await engine.GetAsync("sub-visibility") == "yes" &&
            await engine.GetAsync("sub-ass-override") == "strip" &&
            await engine.GetAsync("secondary-sub-pos") == "21.000000", "local translation style leaked to next item");
        Console.WriteLine("PASS  Subtitle translation · context, validation, whole-track extraction, dual lanes, refresh and restore.");
    }

    private static async Task VerifyTranslationEndpointsAsync()
    {
        foreach (string host in new[]
        {
            "localhost", "127.0.0.1", "[::1]", "10.0.0.1", "10.255.255.254", "172.16.0.1", "172.31.255.254",
            "192.168.1.8", "[fd01:2345::cafe]", "[fc00::42]", "[::ffff:192.168.1.8]"
        })
        {
            var options = new SubtitleTranslationOptions { Endpoint = $"http://{host}:8000/" };
            options.Validate();
            Check(options.ChatEndpoint().PathAndQuery == "/v1/chat/completions", "local service base URL");
        }
        new SubtitleTranslationOptions { Endpoint = "https://192.168.0.2:8443/custom/v1/" }.Validate();
        foreach (string endpoint in new[]
        {
            "http://9.255.255.255", "http://11.0.0.1", "http://172.15.255.255", "http://172.32.0.1",
            "http://192.167.255.255", "http://192.169.0.1", "http://[fe80::1]", "http://[2001:db8::123]",
            "http://[::ffff:203.0.113.2]", "http://192.168.1.8.invalid", "http://localhost.invalid",
            "http://api.openai.com/v1", "http://192.168.0.1@10.0.0.2", "http://10.0.0.2/v1?key=test",
            "http://10.0.0.2:0", "http://10.0.0.2/v1#secret", "ftp://10.0.0.2", "http://0.0.0.0"
        })
            await Expect<ArgumentException>(() => Task.Run(() =>
                new SubtitleTranslationOptions { Endpoint = endpoint, ApiKey = "synthetic" }.Validate()));

        const string root = "http://172.18.1.2:9000/magpie/v1";
        foreach (var key in new[] { "", "synthetic" })
        {
            var options = new SubtitleTranslationOptions
            {
                Endpoint = root + "/chat/completions/", ApiKey = key, Model = "local-model"
            };
            using var http = new HttpClient(new LocalTranslationHandler(root, key));
            var models = await new SubtitleModelCatalog(http).GetAsync(options, default);
            Check(models is ["local-model"], "LAN model list");
            var result = await new SubtitleTranslator(http).TranslateAsync(options, "zh-CN",
                [new(0, 1200, "Ready.")], null, null, default);
            Check(result.Lines is ["准备好了。"], "LAN chat completion");
        }
        Console.WriteLine("PASS  LAN HTTP model discovery, gateway prefixes, optional authentication and address boundaries.");
    }

    private sealed class LocalTranslationHandler(string root, string key) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Check(key.Length == 0 ? !request.Headers.Contains("Authorization") :
                request.Headers.Authorization?.ToString() == $"Bearer {key}", "LAN credential isolation");
            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsoluteUri == root + "/models")
                return new() { Content = new StringContent("""{"data":[{"id":"local-model"}]}""") };
            Check(request.Method == HttpMethod.Post && request.RequestUri?.AbsoluteUri == root + "/chat/completions",
                "LAN translation path");
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Check(body.RootElement.GetProperty("model").GetString() == "local-model" &&
                !body.RootElement.TryGetProperty("response_format", out _) && !body.RootElement.TryGetProperty("store", out _),
                "provider-specific options reached a compatible service");
            const string content = """{"translations":[{"id":1,"text":"准备好了。"}]}""";
            return new() { Content = new StringContent(JsonSerializer.Serialize(new { choices = new[] { new { message = new { content } } } })) };
        }
    }

    private static async Task VerifyModelAsync()
    {
        var settings = new SubtitleTranslationOptions { Endpoint = "https://gateway.invalid/v1/", Model = "test-model", ApiKey = "test-secret" };
        Check(settings.Target("zh-CN") == "zh-CN" && settings.ChatEndpoint().AbsoluteUri == "https://gateway.invalid/v1/chat/completions",
            "UI target or base address");
        new SubtitleTranslationOptions { Endpoint = "http://127.0.0.1:1234/v1/chat/completions" }.Validate();
        await Expect<ArgumentException>(() => Task.Run(() =>
            new SubtitleTranslationOptions { Endpoint = "https://api.openai.com.invalid/v1" }.Validate()));
        Check(SubtitleCue.IsText("ASS") && SubtitleCue.IsText("mov_text") &&
            !SubtitleCue.IsText("hdmv_pgs_subtitle") && !SubtitleCue.IsText("dvd_subtitle"), "bitmap subtitle eligibility");
        foreach (string endpoint in new[] { "file:///service", "http://gateway.invalid", "https://user@gateway.invalid", "https://gateway.invalid/?key=abc" })
            await Expect<ArgumentException>(() => Task.Run(() => new SubtitleTranslationOptions { Endpoint = endpoint, ApiKey = "fake" }.Validate()));
        var input = Enumerable.Range(1, 136).Select(i => new SubtitleCue(i * 2000, i * 2000 + 1300, $"Hello Robin {i}")).ToArray();
        var handler = new TranslationHandler();
        using var client = new HttpClient(handler);
        var translator = new SubtitleTranslator(client);
        var context = new SubtitleContext("Observatory S01E04", new Dictionary<string, string> { ["Hello"] = "你好", ["Elsewhere"] = "他乡" });
        var results = await translator.TranslateAsync(settings, "zh-CN", input, context, null, CancellationToken.None);
        Check(handler.Calls == 3 && results.Lines.SequenceEqual(Enumerable.Range(1, input.Length).Select(i => $"罗宾 {i}")),
            "unordered model results must match original IDs");
        Check(results.Glossary.Count == 3 && results.Glossary["Robin"] == "罗宾", "unverified model terms were saved");
        handler.Error = HttpStatusCode.Unauthorized;
        var error = await Expect<ServiceException>(() => translator.TranslateAsync(settings, "zh-CN", input, null, null, default));
        Check(!error.Message.Contains("test-secret") && handler.Calls == 4, "credential leak or repeated authentication failure");
        handler.Error = HttpStatusCode.OK;
        await Expect<ServiceException>(() => translator.TranslateAsync(settings, "zh-CN", input, null, null, default));
        Check(handler.Calls == 6, "missing ID was accepted or unbounded retries");
        await Expect<OperationCanceledException>(() => translator.TranslateAsync(settings, "zh-CN", input, null, null, new(true)));
        Check(handler.Calls == 6, "canceled request contacted translation service");

        var recovery = new RecoveryHandler();
        using var http = new HttpClient(recovery);
        var translated = await new SubtitleTranslator(http).TranslateAsync(new()
        {
            Endpoint = SubtitleTranslationOptions.OpenAiBase,
            ApiKey = "synthetic",
            IncludeContext = false,
            TargetLanguage = "ja"
        }, "zh-CN", input[..4], context, null, default);
        Check(recovery.BatchSizes.SequenceEqual([4, 4, 2, 2]) &&
            translated.Lines.SequenceEqual(["訳1", "訳2", "訳3", "訳4"]), "rate limit or duplicate-ID recovery");
    }

    private sealed class RecoveryHandler : HttpMessageHandler
    {
        public List<int> BatchSizes { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var format = json.RootElement.GetProperty("response_format");
            Check(!json.RootElement.GetProperty("store").GetBoolean() && format.GetProperty("type").GetString() == "json_schema" &&
                format.GetProperty("json_schema").GetProperty("strict").GetBoolean(),
                "official endpoint options");
            using var prompt = JsonDocument.Parse(json.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
            var input = prompt.RootElement;
            Check(input.GetProperty("background").ValueKind == JsonValueKind.Null &&
                !input.GetProperty("glossary").EnumerateObject().Any() && input.GetProperty("targetLanguage").GetString() == "ja",
                "context or language opt-out ignored");
            var cues = input.GetProperty("cues");
            BatchSizes.Add(cues.GetArrayLength());
            if (BatchSizes.Count == 1)
                return new(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.Zero) } };
            var translations = cues.EnumerateArray().Select(cue =>
            {
                int id = BatchSizes.Count == 2 ? 1 : cue.GetProperty("id").GetInt32();
                return new { id, text = $"訳{id}" };
            });
            var content = "```json\n" + JsonSerializer.Serialize(new { translations }) + "\n```";
            var response = new { choices = new[] { new { message = new { content } } } };
            return new() { Content = new StringContent(JsonSerializer.Serialize(response)) };
        }
    }

    private sealed class TranslationHandler : HttpMessageHandler
    {
        public int Calls;
        public HttpStatusCode? Error;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Check(request.Method == HttpMethod.Post && request.Headers.Authorization?.Parameter == "test-secret" &&
                request.RequestUri?.AbsolutePath == "/v1/chat/completions", "translation authorization");
            var body = await request.Content!.ReadAsStringAsync(ct);
            Check(!body.Contains("test-secret") && !body.Contains("gateway.invalid"), "secret in translation body");
            if (Error != null) return new(Error.Value) { Content = new StringContent("test-secret") };
            using var json = JsonDocument.Parse(body);
            using var prompt = JsonDocument.Parse(json.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
            var data = prompt.RootElement;
            Check(data.GetProperty("background").GetString() == "Observatory S01E04" &&
                data.GetProperty("targetLanguage").GetString() == "zh-CN", "missing show and language context");
            Check(data.GetProperty("glossary").GetProperty("Hello").GetString() == "你好" &&
                !data.GetProperty("glossary").TryGetProperty("Elsewhere", out _), "unrelated vocabulary sent");
            if (Calls > 1)
                Check(data.GetProperty("previous").GetArrayLength() > 4 &&
                    data.GetProperty("glossary").GetProperty("Robin").GetString() == "罗宾", "lost bilingual context or glossary");
            if (Calls == 1) Check(data.GetProperty("upcoming").GetArrayLength() > 0, "lookahead missing");
            var translations = data.GetProperty("cues").EnumerateArray().Reverse().Select(x =>
            {
                int id = x.GetProperty("id").GetInt32();
                return new { id, text = $"罗宾 {id}" };
            });
            var terms = new[] { new { source = "Robin", target = "罗宾" }, new { source = "Ghost", target = "幽灵" } };
            var content = JsonSerializer.Serialize(new { translations, terms });
            var result = new { choices = new[] { new { message = new { content }, finish_reason = "stop" } } };
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(result)) };
        }
    }
}
