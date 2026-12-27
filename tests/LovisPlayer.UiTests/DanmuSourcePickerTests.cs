using System.Net;
using System.Windows.Controls;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Controls;

namespace LovisPlayer.UiTests;

internal sealed partial class DanmuPlayerFixture
{
    private static async Task CheckSourcePickerAsync(PlayerOverlay owner, Func<Func<bool>, string, Task> until)
    {
        using var server = new SearchServers();
        using var client = new HttpClient(server);
        var sources = new DanmuSources(client, [Address, "https://second.invalid/secret", "https://offline.invalid/key"]);
        var target = DanmuQuery.FromFileTitle("观测站 S02E05")!;
        var picker = new DanmuPicker(owner, sources, target.Title, target, default);
        var work = owner.Dispatcher.InvokeAsync(picker.ShowDialog).Task;
        try
        {
            await until(() => owner.OwnedWindows.OfType<Sheet>().Any(s => s.IsVisible), "No source picker.");
            var sheet = owner.OwnedWindows.OfType<Sheet>().Single(s => s.IsVisible);
            var source = Find<ComboBox>(sheet.Body, "搜索来源")!;
            var submit = Find<Button>(sheet.Body, "搜索")!;
            Verify(source.Items.Count == 4 && source.SelectedIndex == 0 && source.Items[0].ToString() == "全部来源" &&
                source.Items[2].ToString() == "来源 2", "Unexpected source label or default.");
            source.SelectedIndex = 2;
            Verify(server.Hits == 0, "Changing the source sent a query without confirmation.");
            Click(submit);
            Button? Result(string origin) => Find<Button>(sheet.Body, Format.Join("观测站 第二季", origin));
            await until(() => Result("来源 2")?.IsEnabled == true, "Filtering the search by source failed.");
            Verify(server.Hits == 1, "A dedicated search queried other sources.");
            source.SelectedIndex = 0;
            Verify(Result("来源 2") == null, "A result from the previous source remained selectable.");
            Click(submit);
            await until(() => Result("2 个来源")?.IsEnabled == true, "Grouped catalogs did not render.");
            var status = sheet.Body.Children.OfType<DockPanel>().SelectMany(p => p.Children.OfType<TextBlock>()).Single();
            Verify(status.Text.Contains("1 个来源不可用") && !status.Text.Contains("invalid"),
                "An unavailable service was hidden or an address was exposed.");
            Click(Result("2 个来源")!);
            Button? Episode() => Find<Button>(sheet.Body, Format.Join("第5集", "2 个来源", "第 5 集"));
            await until(() => Episode()?.IsEnabled == true, "Matching episodes were not grouped.");
            Click(Episode()!);
            await work.WaitAsync(Deadline);
            Verify(picker.Selection is { Sources: 2, Comments.Count: 3 } selection &&
                selection.Comments.Select(c => c.Text).SequenceEqual(["合并", "甲", "乙"]) && server.Hits == 8,
                "Manual source aggregation or comment deduplication failed.");
        }
        finally
        {
            foreach (var sheet in owner.OwnedWindows.OfType<Sheet>().Where(w => w.IsVisible).ToList()) sheet.Close();
            await work.WaitAsync(Deadline);
        }
        Console.WriteLine("PASS  Manual source switch, partial results, grouped seasons and aggregated comments.");
    }

    private sealed class SearchServers : HttpMessageHandler
    {
        public int Hits;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Hits);
            var uri = request.RequestUri!;
            bool first = uri.Host == "danmu.invalid";
            return Task.FromResult(uri.Host == "offline.invalid" ? new HttpResponseMessage(HttpStatusCode.NotFound) :
                uri.AbsolutePath.Split("/api/v2/")[1] switch
                {
                    "search/anime" => Json("""{"animes":[{"animeId":1,"animeTitle":"观测站 第二季"}]}"""),
                    "bangumi/1" => Json("""{"bangumi":{"episodes":[{"episodeId":5,"episodeTitle":"第5集"}]}}"""),
                    "comment/5" => Json(first
                        ? """{"comments":[{"p":"1,1,1,u","m":"合并"},{"p":"2,1,1,u","m":"甲"}]}"""
                        : """{"comments":[{"p":"1,1,1,u","m":"合并"},{"p":"3,1,1,u","m":"乙"}]}"""),
                    _ => throw new InvalidOperationException("Unexpected source picker route.")
                });
        }
    }
}
