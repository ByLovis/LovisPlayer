using System.Text.Json;
using LovisPlayer.Core;

namespace LovisPlayer.Tests;

internal static partial class DanmuApiTests
{
    private const string Show = "老友记";
    private const string Season8 = "老友记 第八季(2001)【电视剧】from tencent";
    private const string Number5 = "【qq】 老友记 第 八季 第5集";

    private static async Task SeasonMatchingAsync()
    {
        var target = DanmuQuery.FromMedia(new MediaItem
        {
            Type = "Episode",
            SeriesName = Show,
            ParentIndexNumber = 8,
            IndexNumber = 5
        })!;
        Ensure(target is { Title: Show, Season: 8, Episode: 5, MatchName: "老友记 S08E05" }, "metadata");
        foreach (string name in new[] { "老友记S08E05", "老友记.S08.E05.1080p.WEB-DL.mkv",
                     "老友记_第八季_第五集.mp4", "老友记 第 ８ 季 第 ０５ 话", "老友记 Season 8 Episode 5",
                     "老友记第八季第5集", "老友记s8ep05", "老友记.第8季.E05",
                     "老友记.8x05.mkv", "老友记08X05", "老友记 ８ｘ０５", "老友记_08x05_1080p.mp4",
                     "老友记.8x05.1920x1080.DDP5.1.x264.mkv", "老友记.S08E05.7.1x265.mkv" })
            Ensure(DanmuQuery.FromFileTitle(name) == target, $"season normalization ({name})");
        Ensure(DanmuQuery.FromMedia(new MediaItem
        {
            Type = "Episode",
            SeriesName = "老友记第八季",
            IndexNumber = 5
        }) == target, "explicit season embedded in series metadata");
        Ensure(DanmuQuery.FromMedia(new MediaItem
        {
            Type = "Episode",
            SeriesName = "老友记第七季",
            ParentIndexNumber = 8,
            IndexNumber = 5
        }) == null, "conflicting season metadata");
        foreach (string title in new[] { "电影.1920x1080", "电影.3840X2160.10bit", "电影.640x48",
                     "电影.16x9", "电影.DTS-HD.MA.5.1x264", "电影.DDP7.1x265", "电影.2x264", "电影.A8x05B" })
            Ensure(DanmuQuery.FromFileTitle(title + ".mkv") == new DanmuQuery(title, title),
                $"dimensions or encoder tag interpreted as an episode ({title})");
        foreach (string name in new[] { "S08E05", "老友记 S08E05-E06", "老友记第八季第5集第6集", "老友记 S08E05 token=private",
                     "8x05", "老友记 8x00", "老友记 8x05-06", "老友记 8x05 8x06", "老友记 S07E05 8x05" })
            Ensure(DanmuQuery.FromFileTitle(name) == null, "ambiguous or sensitive file name");
        Ensure(DanmuQuery.FromFileTitle("剧名第二十一季第一百零五集")?.MatchName == "剧名 S21E105",
            "Chinese positional numbers");
        Ensure(DanmuQuery.ForSearch(Show, target) == target && DanmuQuery.ForSearch("老友记 第8季", target) == target &&
            DanmuQuery.ForSearch("另一部剧", target).Season == null && DanmuQuery.ForSearch("老友记第7季", target).Season == 7,
            "search context must not follow an unrelated user query");
        Ensure(DanmuQuery.ForSearch("老友记 8x05", null) is { Title: Show, Season: 8, Episode: 5 } &&
            target.Matches(new DanmuEpisode(85, Season8, "【qq】 老友记 08x05", null)) &&
            !target.Matches(new DanmuEpisode(75, Season8, "【qq】 老友记 7x05", 5)),
            "manual and provider compact markers must preserve both ordinals");
        Ensure(target.Matches(new DanmuProgram(8, Season8, "电视剧", 24)) &&
            target.Matches(new DanmuEpisode(85, Season8, Number5, null)), "live-style provider labels");
        foreach (var item in new DanmuEpisode[]
        {
            new(1, "老友记 第七季", "第5集", 5), new(2, "老友记", "第5集", 5),
            new(3, Season8, "第十五集", 5), new(4, Season8, "第5集预告", 5),
            new(5, "老友记 重聚特辑 第八季", "第5集", 5), new(6, "老友陪看 第八季", "第5集", 5),
            new(7, Season8, "【qq】 老友记 第七季 第5集", null), new(8, Season8, "第5集", 15),
            new(9, "老友记 第十八季", "第5集", 5), new(10, Season8, "老友记 第八季(2021) 第5集", 5)
        })
            Ensure(!target.Matches(item), $"wrong season, episode, edition or preview accepted ({item.Id})");
        Ensure(DanmuQuery.FromFileTitle("剧名 S00E01")!.Matches(new DanmuEpisode(1, "剧名 特别篇", "第一集", 1)) &&
            !DanmuQuery.FromFileTitle("剧名 S00E01")!.Matches(new DanmuEpisode(1, "剧名", "第一集", 1)),
            "specials must not bind to the first regular episode");

        var anime = DanmuQuery.FromFileTitle("葬送的芙莉莲 S01E01.mkv")!;
        const string unnumbered = "葬送的芙莉莲(2023)【日本动漫】from bilibili";
        Ensure(anime.Matches(new DanmuProgram(1, unnumbered, "动漫", 28)) &&
            anime.Matches(new DanmuEpisode(1, unnumbered, "【bilibili】第1话 旅程结束", null)) &&
            anime.Matches(new DanmuEpisode(1, unnumbered, "【bili】01 旅程结束", null)) &&
            anime.Matches(new DanmuEpisode(1, unnumbered, "旅程结束", 1)), "seasonless anime entries");
        Ensure(!DanmuQuery.FromFileTitle("葬送的芙莉莲 S02E01.mkv")!.Matches(new DanmuEpisode(1, unnumbered, "第一话", 1)) &&
            !anime.Matches(new DanmuProgram(1, unnumbered, "电影", 1)) &&
            !anime.Matches(new DanmuEpisode(1, unnumbered, "【bili】第一话 预告", 1)), "unverified sequel or movie");
        Ensure(target.Matches(new DanmuEpisode(1, "", "老友记第八季第5集", null)) &&
            !target.Matches(new DanmuEpisode(1, Season8, "另一部作品 第5集", 5)),
            "complete episode label or inconsistent show name");
        Ensure(DanmuQuery.FromFileTitle("剧名 S00E01")!.Matches(new DanmuEpisode(1, "剧名", "特别篇 第1集", 1)),
            "explicit special in episode metadata");

        const string exact = """
            {"success":true,"isMatched":true,"matches":[{"animeId":18,"episodeId":85,
            "animeTitle":"老友记 第八季(2001)【电视剧】from tencent","episodeTitle":"【qq】 老友记 第 八季 第5集"}]}
            """;
        const string wrongSeason = """
            {"isMatched":true,"matches":[{"animeId":17,"episodeId":75,"animeTitle":"老友记 第七季","episodeTitle":"第5集"}]}
            """;
        const string wrongEpisode = """
            {"isMatched":true,"matches":[{"animeId":18,"episodeId":86,"animeTitle":"老友记 第八季","episodeTitle":"第6集"}]}
            """;
        const string missed = """{"isMatched":false,"matches":[]}""";
        const string results = """
            {"animes":[{"animeId":14,"animeTitle":"老友记重聚特辑"},{"animeId":17,"animeTitle":"老友记 第七季"},
              {"animeId":18,"animeTitle":"老友记 第八季(2001)【电视剧】from tencent","episodeCount":24},
              {"animeId":19,"animeTitle":"老友记第8季(2001)【电视剧】from iqiyi","episodeCount":24}]}
            """;
        const string episodes = """
            {"bangumi":{"episodes":[{"episodeId":80,"episodeTitle":"【qq】 第5集预告","episodeNumber":"5"},
               {"episodeId":85,"episodeTitle":"【qq】 老友记 第 八季 第5集","episodeNumber":"五"}]}}
            """;
        const string duplicate = """
            {"bangumi":{"episodes":[{"episodeId":85,"episodeTitle":"第5集"},{"episodeId":86,"episodeTitle":"第5集"}]}}
            """;

        async Task CheckCalls(string primary, string? search, string? detail, long? expected,
            string filename = "老友记S08E05")
        {
            var paths = new List<string>();
            using var http = new HttpClient(new Mock(async (request, ct) =>
            {
                string path = request.RequestUri!.AbsoluteUri;
                paths.Add(path);
                if (path == Api + "match")
                {
                    using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                    Ensure(json.RootElement.GetProperty("fileName").GetString() == target.MatchName, "normalized fileName");
                    return Json(primary);
                }
                if (search != null && path == Api + "search/anime?keyword=" + Uri.EscapeDataString(Show)) return Json(search);
                if (detail != null && path == Api + "bangumi/18") return Json(detail);
                throw new InvalidOperationException("Unexpected fallback request");
            }));
            var selected = await new DanmuApi(http, Root).MatchAsync(filename);
            Ensure(selected?.Id == expected && paths.Count == 1 + (search != null ? 1 : 0) + (detail != null ? 1 : 0),
                "episode match or request budget");
        }

        await CheckCalls(exact, null, null, 85);
        await CheckCalls(exact, null, null, 85, "老友记.08X05.mkv");
        await CheckCalls(wrongSeason, """{"animes":[]}""", null, null, "老友记.8x05.mkv");
        await CheckCalls(wrongSeason, results, episodes, 85, "老友记.8x05.mkv");
        await CheckCalls(wrongEpisode, null, episodes, 85);
        await CheckCalls(wrongSeason, results, episodes, 85);
        await CheckCalls(missed, results, episodes, 85);
        await CheckCalls(missed, results.Replace("第8季(2001)", "第8季(2021)"), null, null);
        await CheckCalls(missed, results.Replace("from iqiyi", "from tencent"), null, null);
        await CheckCalls(missed, results, duplicate, null);
        const string collection = """{"animes":[{"animeId":18,"animeTitle":"老友记"}]}""";
        await CheckCalls(missed, collection, episodes, 85);
        await CheckCalls(missed, collection, episodes.Replace("第 八季 ", ""), null);
        await CheckCalls(missed, results, episodes.Replace("第 八季 ", "第 七季 "), null);
        await CheckCalls(missed, results, episodes.Replace("五", "第五集"), 85);
        await CheckCalls(missed, results, episodes.Replace("\"episodes\":", "\"animeTitle\":\"老友记第八季(2021)\",\"episodes\":"), null);
        await CheckCalls(missed, """{"animes":[{"animeId":17,"animeTitle":"老友记 第七季"}]}""", null, null);
        Console.WriteLine("PASS  danmu_api Chinese season/episode labels, provider ranking, ambiguity and bounded fallback.");
    }
}
