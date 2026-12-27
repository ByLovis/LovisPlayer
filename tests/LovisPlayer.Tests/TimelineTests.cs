using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;
using LovisPlayer.Core;

namespace LovisPlayer.Tests;

public static class TimelineTests
{
    public static async Task RunAsync()
    {
        ParseXml();
        ParseJson();
        RejectUnsafeInput();
        BuildTemplate();
        await DanmuApiTests.RunAsync();
        ScheduleComments();
        CorrectClockWithoutReflow();
        CheckCollisions();
        SkipMarkers();
        SkipRules();
        SkipChapterSources();
        SkipRefresh();
    }

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("Timeline: " + reason);
    }

    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Timeline expected " + typeof(T).Name);
    }

    private static IReadOnlyList<DanmakuComment> Parse(string text) =>
        DanmakuParser.Parse(Encoding.UTF8.GetBytes(text));

    private static void ParseXml()
    {
        string xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <i><chatserver>example</chatserver><d p="1.25,1,24,16777215,123">晚一点</d><d p="0,5,20,65535"> A&amp;B </d>
            <d p="0,4,24,0"><![CDATA[<字幕>]]></d><d p="4.8,6,24,255">反向</d>
            <d p="0,7,24,0">脚本</d><d p="NaN,1,24,1">坏时间</d><d p="-1,1,24,1">负数</d>
            <d p="0">缺少参数</d><d p="1,1,24,1">  </d></i>
            """;
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var c = Parse(xml);
            Check(c.Count == 4, "XML count, adjacent elements or invalid fields");
            Check(c[0] == new DanmakuComment(0, "A&B", 65535, DanmakuMode.Top), "XML escaping and ARGB");
            Check(c[1] == new DanmakuComment(0, "<字幕>", 0, DanmakuMode.Bottom), "CDATA and stable order");
            Check(c[2] == new DanmakuComment(1.25, "晚一点"), "locale-independent time");
            Check(c[3] == new DanmakuComment(4.8, "反向", 255, DanmakuMode.Reverse), "reverse mode");
        }
        finally { CultureInfo.CurrentCulture = culture; }
    }

    private static void ParseJson()
    {
        string json = """
            {"count":5,"comments":[
              {"p":"0.1,1,66051,7654","m":"第一行\n第二行","cid":1},
              {"m":"顶\u202e部","p":"10,5,16711680,sender"},
              {"time":"5.5","mode":4,"color":"#ABCDEF","text":"底部"},
              {"progress":1234,"content":"普通文本","color":4294967295},
              {"time":2,"text":{"key":"忽略"}},
              {"time":{},"content":"错误时间"},
              {"p":"2,8,0,id","m":"脚本"}
            ]}
            """;
        var c = Parse("\uFEFF" + json);
        Check(c.Count == 4, "JSON count");
        Check(c[0] == new DanmakuComment(.1, "第一行 第二行", 0x010203), "dandanplay packed color");
        Check(c[1] == new DanmakuComment(1.234, "普通文本"), "millisecond times and alpha masking");
        Check(c[2] == new DanmakuComment(5.5, "底部", 0xABCDEF, DanmakuMode.Bottom), "CSS color");
        Check(c[3] == new DanmakuComment(10, "顶 部", 0xFF0000, DanmakuMode.Top), "bidi cleanup");
        Check(Parse("""[{"seconds":0,"text":"hi"}]""").Count == 1, "root array");
        Check(Parse("""{"data":{"elems":[{"progress":500,"content":"x"}]}}""")[0].Seconds == .5, "nested array");
        Check(Parse("""{"data":["unrelated",true,0,{}]}""").Count == 0, "ignore unrelated metadata");
        var rows = Parse("""{"code":0,"data":[[10,0,0,"u","滚动"],[5,1,255,"u","顶部"],[20,2,"#F38","u","底部"]]}""");
        Check(rows[0].Mode == DanmakuMode.Top && rows[1].Mode == DanmakuMode.Scroll &&
            rows[2] == new DanmakuComment(20, "底部", 0xFF3388, DanmakuMode.Bottom), "DPlayer tuple fields and short CSS color");
        Check(Parse("""[{"time":0,"type":"top","text":"fixed"}]""")[0].Mode == DanmakuMode.Top, "DPlayer text mode");
    }

    private static void RejectUnsafeInput()
    {
        Throws<XmlException>(() => Parse("""<!DOCTYPE i [<!ENTITY test "secret">]><i><d p="0,1,25,1">&test;</d></i>"""));
        Throws<InvalidDataException>(() => Parse(string.Concat(Enumerable.Repeat("<a>", 28)) + string.Concat(Enumerable.Repeat("</a>", 28))));
        Throws<JsonException>(() => Parse(new string('[', 30) + new string(']', 30)));
        Throws<JsonException>(() => Parse("""{"text":"\uD801","time":1}"""));
        Throws<InvalidDataException>(() => Parse("not a supported format"));
        Throws<InvalidDataException>(() => DanmakuParser.Parse(new byte[DanmakuParser.MaxBytes + 1]));
        Throws<OperationCanceledException>(() => DanmakuParser.Parse([], new CancellationToken(true)));
        var longText = new string('a', DanmakuParser.MaxTextLength + 1);
        Check(Parse($"<i><d p=\"0,1,25,1\">{longText}</d></i>").Count == 0, "oversized single entry");
    }

    private static void BuildTemplate()
    {
        var episode = new MediaItem
        {
            Type = "Episode",
            Id = "a/b",
            SeriesId = "a+b",
            SeriesName = "标题 & #{id}",
            Name = "hidden",
            ParentIndexNumber = 2,
            IndexNumber = 12
        };
        var uri = DanmakuLoader.BuildUri("https://example.org/d/{id}/{season}/{episode}?series={seriesId}&q={title}", episode);
        Check(uri.AbsoluteUri == "https://example.org/d/a%2Fb/2/12?series=a%2Bb&q=" +
            Uri.EscapeDataString(episode.SeriesName), "template must encode all fields exactly once");
        foreach (string bad in new[] { "file:///C:/video", "rtsp://example.org/x", "https://a:p@example.org/d",
                     "https://{title}.example.org/d", "https://example.org/{token}", "https://example.org/d#fragment" })
            Throws<ArgumentException>(() => DanmakuLoader.BuildUri(bad, episode));
        foreach (string id in new[] { "//malicious.test", "https://private.test/video?api_key=secret", @"C:\私有目录\视频.mkv" })
            Throws<InvalidDataException>(() => DanmakuLoader.BuildUri("https://example.org/d/{id}", new MediaItem { Id = id }));
        Check(DanmakuLoader.BuildUri("https://example.org/d/{episode}", new MediaItem
        {
            Name = "https://private.test/hidden",
            IndexNumber = 1
        }).AbsoluteUri == "https://example.org/d/1", "an unselected field must not be inspected or sent");
    }

    private static void ScheduleComments()
    {
        DanmakuComment[] comments =
        [
            new(0, "ban"), new(0, "剧透测试"), new(0, "bottom", Mode: DanmakuMode.Bottom),
            new(0, "top", Mode: DanmakuMode.Top), new(0, "middle", Mode: DanmakuMode.Reverse),
            new(0.1, "no free row"), new(20, "next")
        ];
        var options = new DanmakuOptions { MaxRows = 3, Duration = 8, BlockedWords = "BAN；剧透、其他" };
        var scheduler = new DanmakuScheduler(comments, options, 800, 20, _ => 100);
        Check(scheduler.Advance(-1).IsEmpty, "positive delay");
        var atStart = scheduler.Advance(0);
        Check(atStart.Length == 3 && atStart[0].Row == 2 && atStart[1].Row == 0 && atStart[2].Row == 1,
            "keyword filter and top/bottom rows");
        Check(atStart[2].LeftAt(0) == -100 && atStart[2].LeftAt(8) == 800, "reverse movement");
        Check(atStart[0].LeftAt(4) == 350, "centered text");
        Check(scheduler.Advance(1).Length == 3 && scheduler.Advance(5).Length == 1, "fixed text expires first");
        Check(scheduler.Advance(8).IsEmpty && scheduler.Advance(22)[0].Comment.Text == "next", "forward seek");
        Check(scheduler.Advance(3).Length == 3 && scheduler.Advance(3).Length == 3, "backward seek and pause");
        Check(scheduler.Advance(21).Length == 1 && scheduler.Advance(200).IsEmpty, "far seek");

        var dense = Enumerable.Range(0, 100_000).Select(_ => new DanmakuComment(100, "dense")).ToArray();
        int measures = 0;
        var stress = new DanmakuScheduler(dense, options, 800, 3, _ => { measures++; return 60; });
        Check(stress.Advance(101).Length == 3 && measures == 3, "skip saturated lanes before measuring");
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) _ = stress.Advance(101 + i / 1000d).Length;
        Check(GC.GetAllocatedBytesForCurrentThread() == before, "no steady-state heap allocations in scheduler");
    }

    private static void CorrectClockWithoutReflow()
    {
        // The first sprite occupies the top lane when the fixed message arrives. On pause
        // the interpolated clock can be a fraction of a frame ahead of the decoder.
        DanmakuComment[] comments =
        [
            new(0, "first"), new(6, "hold", Mode: DanmakuMode.Top), new(8.5, "next")
        ];
        int measures = 0;
        var scheduler = new DanmakuScheduler(comments, new DanmakuOptions { Duration = 8 }, 800, 2,
            _ => { measures++; return 96; });
        scheduler.Advance(0);
        scheduler.Advance(6);
        var held = scheduler.Advance(8.2)[0];
        Check(held.Row == 1 && held.Comment.Text == "hold", "the fixed comment must initially use the next lane");
        Check(scheduler.Advance(8.18)[0] == held && measures == 2, "a clock correction moved or remeasured a visible comment");
        Check(scheduler.Advance(7.99).Length == 2, "rewinding past a scrolling expiry must restore the comment");
        Check(scheduler.Advance(8.5).Length == 2 && scheduler.Advance(8.49).Length == 1,
            "a small seek before a start left a future comment visible");
        Check(scheduler.Advance(11).Length == 1 && scheduler.Advance(10.99).Length == 2,
            "rewinding across a fixed comment's shorter lifetime must restore it");
        Check(scheduler.Advance(0).Length == 1 && scheduler.Advance(-.01).IsEmpty,
            "a delay adjustment crossing zero left a stale comment");
    }

    private static void CheckCollisions()
    {
        var random = new Random(839);
        var comments = Enumerable.Range(0, 3000)
            .Select(i => new DanmakuComment(i / 80d, new string('x', random.Next(1, 60)), Mode: (DanmakuMode)random.Next(4)))
            .ToArray();
        var scheduler = new DanmakuScheduler(comments, new DanmakuOptions { Duration = 5 }, 1280, 8, c => c.Text.Length * 17);
        for (int tick = 0; tick < 2800; tick++)
        {
            double time = tick / 60d;
            var frame = scheduler.Advance(time);
            Check(frame.Length <= DanmakuScheduler.MaxVisible, "visible sprite bound");
            for (int i = 0; i < frame.Length; i++)
            {
                ref readonly var a = ref frame[i];
                for (int j = i + 1; j < frame.Length; j++)
                {
                    ref readonly var b = ref frame[j];
                    if (a.Row != b.Row) continue;
                    Check(a.LeftAt(time) + a.Width < b.LeftAt(time) || b.LeftAt(time) + b.Width < a.LeftAt(time),
                        "two comments with different speeds crossed in one lane");
                }
            }
        }
    }

    private static MediaChapter Chapter(double time, string? name = null, string? marker = null) =>
        new() { StartPositionTicks = TimeSpan.FromSeconds(time).Ticks, Name = name, MarkerType = marker };

    private static void SkipMarkers()
    {
        MediaChapter[] chapters =
        [
            Chapter(95, marker: "IntroEnd"), Chapter(0, "OP"), Chapter(4, marker: "IntroStart"),
            Chapter(1090, marker: "CreditsStart"), Chapter(1150, "彩蛋")
        ];
        Check(JsonSerializer.Deserialize<PlaybackOptions>("""{"Skip":1}""")?.Skip == SkipMode.Delayed &&
            JsonSerializer.Deserialize<PlaybackOptions>("""{"Skip":2}""")?.Skip == SkipMode.Off &&
            JsonSerializer.Deserialize<PlaybackOptions>("""{"Skip":3}""")?.Skip == SkipMode.Auto &&
            JsonSerializer.Deserialize<PlaybackOptions>("""{"Skip":99}""")?.Skip == SkipMode.Prompt,
            "persisted skip settings retain their behavior");
        var s = new SkipController(chapters, 1200);
        Check(s.Update(3.9, SkipMode.Auto) == null, "do not skip prelude");
        Check(s.Update(4, SkipMode.Prompt) is { Start: 4, Target: 95, IsCredits: false, Auto: false }, "authoritative markers");
        Check(s.Update(20, SkipMode.Prompt)?.Label == "跳过片头", "prompt remains");
        Check(s.Update(21, SkipMode.Delayed) is { Mode: SkipMode.Delayed, Auto: true } &&
            s.Update(21.5, SkipMode.Delayed)?.Mode == SkipMode.Delayed,
            "delayed cue survives the countdown");
        Check(s.Update(21.6, SkipMode.Auto)?.Mode == SkipMode.Auto, "immediate skip mode is distinct");
        s.Dismiss();
        Check(s.Update(22, SkipMode.Auto) == null, "one automatic skip");
        Check(s.Update(100, SkipMode.Prompt) == null && s.Update(20, SkipMode.Auto) == null, "rewind to watch");
        Check(s.Update(1090, SkipMode.Off) == null, "off");
        Check(s.Update(1100, SkipMode.Prompt) is { IsCredits: true, Target: 1150 }, "preserve the after-credits scene");
        s.Dismiss();
        Check(s.Update(1105, SkipMode.Auto) == null, "dismissal");
        s = new SkipController(chapters, 1200);
        s.UserSeek(32);
        Check(s.Update(32, SkipMode.Auto) is { Auto: false, IsCredits: false } &&
            s.Update(32.5, SkipMode.Delayed)?.Mode == SkipMode.Prompt, "explicit seek must not jump");
        Check(s.Update(33, SkipMode.Prompt)?.Label == "跳过片头", "manual skip remains available after seek");
        s.Dismiss();
        Check(s.Update(34, SkipMode.Auto) == null, "dismissed manual skip stays hidden");
        Check(s.Update(1091, SkipMode.Delayed) is { Mode: SkipMode.Delayed, IsCredits: true, Target: 1150 },
            "seeking intro must not consume credits or the post-credits scene");
        Check(new SkipController(chapters, 1200).Update(95, SkipMode.Prompt) == null, "exclusive end");
        Check(new SkipController([Chapter(90, marker: "IntroEnd")], 1200).Intro?.Start == 0, "lone end");
        Check(new SkipController([Chapter(22, "OP"), Chapter(95, marker: "IntroEnd")], 1200).Intro?.Start == 22,
            "preserve a named prelude before an end-only server marker");
        Check(new SkipController([Chapter(900, marker: "CreditsStart"), Chapter(900.03, "Chapter 10"),
            Chapter(990, "预告")], 1000).Credits?.Target == 990, "ignore near-duplicate container chapter timestamps");
        Check(new SkipController([Chapter(20, marker: "IntroStart"), Chapter(400, "Part A")], 1200).Intro == null, "orphan start");
        Check(new SkipController([Chapter(49, marker: "IntroEnd"), Chapter(55, marker: "IntroStart")], 100).Intro == null,
            "malformed ordering");
    }

    private static void SkipRules()
    {
        MediaChapter[] chapters =
        [
            Chapter(0, "Cold open"), Chapter(35, "Chapter 02 - Opening Credits"), Chapter(120, "Part A"),
            Chapter(600, "Ending the story"), Chapter(900, "片尾曲")
        ];
        var defaults = new SkipRule(10, 60);
        var s = new SkipController(chapters, 1000, fallback: defaults);
        Check(s.Intro is { Start: 35, Target: 120 } && s.Credits is { Start: 900, Target: 1000 }, "named cues");
        s = new SkipController(chapters, 1000, new SkipRule(42, 0), defaults);
        Check(s.Intro?.Target == 42 && s.Credits?.Start == 900, "override opening only");
        s = new SkipController(null, 1000, fallback: defaults);
        Check(s.Intro?.Target == 10 && s.Credits?.Start == 940, "global fallback");
        s = new SkipController(null, 1000, new SkipRule(0, 100), defaults);
        Check(s.Intro == null && s.Credits?.Start == 900, "explicit zero disables that side of global fallback");
        s = new SkipController(null, 40, new SkipRule(30, 30));
        Check(s.Intro == null && s.Credits == null, "do not skip an entire short episode");
        s = new SkipController([Chapter(40, "Operation"), Chapter(100, "Ending the story")], 1000);
        Check(s.Intro == null && s.Credits == null, "avoid substring false positives");
        s = new SkipController(null, double.NaN, fallback: defaults);
        Check(s.Intro == null && s.Credits == null && s.Update(double.NaN, SkipMode.Auto) == null, "unknown duration");
    }

    private static void SkipChapterSources()
    {
        var item = new MediaItem
        {
            Chapters = [null!, Chapter(0, marker: "IntroStart"), Chapter(90, marker: "IntroEnd"),
                Chapter(990, marker: "CreditsStart")],
            MediaSources =
            [
                null!,
                new() { Id = "other", Chapters = [Chapter(10, marker: "IntroEnd")] },
                new() { Id = "alternate", Chapters = [Chapter(25, marker: "IntroStart"), Chapter(105, marker: "IntroEnd"),
                    null!, Chapter(1110, marker: "CreditsStart"), Chapter(1180, "彩蛋")] }
            ]
        };
        var ticket = new MediaSource
        {
            Id = "alternate",
            Chapters = [null!, Chapter(40, marker: "IntroStart"), Chapter(130, marker: "IntroEnd")]
        };
        var resolved = new SkipController(null, 1200, serverChapters: MediaChapter.ForPlayback(item, ticket));
        Check(resolved.Intro is { Start: 40, Target: 130 } && resolved.Credits is { Start: 1110, Target: 1180 },
            "playback markers and matching edition details take precedence over item-level markers");
        var detail = new SkipController(null, 1200, serverChapters: MediaChapter.ForPlayback(item,
            new MediaSource { Id = "alternate", Chapters = [null!] }));
        Check(detail.Intro is { Start: 25, Target: 105 }, "null playback chapters must fall back to the selected version");
        var common = new SkipController([null!], 1200, serverChapters: MediaChapter.ForPlayback(item,
            new MediaSource { Id = "missing" }));
        Check(common.Intro is { Start: 0, Target: 90 }, "never borrow another version's markers");
        var partial = new SkipController([Chapter(12, "OP"), Chapter(1150, "彩蛋")], 1200,
            serverChapters: [[Chapter(88, marker: "IntroEnd"), Chapter(1100, marker: "CreditsStart"), Chapter(1180, "预告")]]);
        Check(partial.Intro is { Start: 12, Target: 88 } && partial.Credits is { Start: 1100, Target: 1150 },
            "embedded boundaries still protect the cold open and post-credits scene");
    }

    private static void SkipRefresh()
    {
        var unknown = new SkipController(null, 0);
        unknown.UserSeek(10);
        var initial = new SkipController(null, 1200, new SkipRule(60, 100));
        initial.PreserveDecisions(unknown);
        Check(initial.Update(12, SkipMode.Auto) is { Auto: false }, "a seek predating chapter discovery stays manual");
        initial.Dismiss();
        var updated = new SkipController(null, 1201, new SkipRule(60, 100));
        updated.PreserveDecisions(initial);
        Check(updated.Update(15, SkipMode.Prompt) == null && updated.Update(1110, SkipMode.Auto) is { Auto: true },
            "a duration correction must not revive a dismissed opening or suppress credits");
        updated.Dismiss();
        var late = new SkipController([Chapter(65, marker: "IntroEnd"), Chapter(1105, marker: "CreditsStart")], 1201);
        late.PreserveDecisions(updated);
        Check(late.Update(1115, SkipMode.Auto) == null && late.Update(19, SkipMode.Prompt) == null,
            "late markers must preserve both decisions after a rewind");
        var edited = new SkipController([Chapter(65, marker: "IntroEnd")], 1201, new SkipRule(0, 50));
        edited.PreserveDecisions(late, rulesChanged: true);
        Check(edited.Update(21, SkipMode.Auto) == null && edited.Update(1160, SkipMode.Auto) is { Auto: true },
            "editing only the ending must not re-arm the opening");
        Check(new SkipController(null, 1201, new SkipRule(60, 100)).Update(10, SkipMode.Auto) is { Auto: true },
            "a new title starts with independent decisions");
    }
}
