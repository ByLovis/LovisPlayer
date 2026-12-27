using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

internal static partial class Program
{
    private static async Task VerifySettingsCatalogAsync(MainWindow shell, string path)
    {
        string[] tabs = ["画面与 HDR", "播放", "片头片尾", "音轨与字幕", "弹幕", "媒体库", "快捷键", "关于"];
        void CheckTabs(string active)
        {
            double right = 0;
            foreach (var tab in tabs)
            {
                var button = FindButtons(shell.Page, tab).Single();
                var text = Descendants<TextBlock>(button).Single(t => t.Text == tab);
                double x = button.TranslatePoint(default, shell.Page).X;
                double label = text.TranslatePoint(default, button).X;
                if (!button.IsVisible || !text.IsVisible ||
                    (AutomationProperties.GetItemStatus(button) == "当前分类") != (tab == active) ||
                    x < right - 1 || x + button.ActualWidth > shell.Page.ActualWidth + 1 ||
                    label < -1 || label + text.ActualWidth > button.ActualWidth + 1)
                    throw new TestFailure($"Clipped, overlapping or inactive setting tab '{tab}' at {shell.Width} DIP.");
                right = x + button.ActualWidth;
            }
        }

        shell.Height = 838;
        await Idle(shell);
        CheckTabs("音轨与字幕");
        Require(shell, "音频直通");
        Require(shell, "编辑语言");
        if (_captures != null) await Until(() => !shell.Notice.IsVisible);
        await CaptureAsync(shell, "settings-tracks", 0);
        foreach (var (tab, control) in new[]
        {
            ("画面与 HDR", "播放 HDR10 测试片"), ("播放", "预载下一集"), ("片头片尾", "默认片尾"),
            ("媒体库", "切换服务器"), ("快捷键", "收起或展开侧栏"), ("关于", "LovisPlayer"), ("弹幕", "配置服务")
        })
        {
            await ClickAsync(shell, tab);
            CheckTabs(tab);
            Require(shell, control);
            if (tab == "画面与 HDR") await CaptureAsync(shell, "settings-display");
            if (tab == "弹幕") await CaptureAsync(shell, "settings-danmu", 0);
            if (tab == "片头片尾") await CaptureAsync(shell, "settings-skip", 0);
            if (tab == "播放") await CaptureAsync(shell, "settings-playback", 0);
            if (tab == "媒体库") await CaptureAsync(shell, "settings-library", 0);
        }

        foreach (int width in new[] { 852, 1069, 1070, 1290 })
        {
            shell.Width = width;
            shell.Height = width == 852 ? 568 : 838;
            await Idle(shell);
            CheckTabs("弹幕");
            if (width == 852) await CaptureAsync(shell, "settings-narrow", 0);
        }

        var filter = Descendants<TextBox>(shell.Page).Single(t => AutomationProperties.GetName(t) == "查找设置");
        async Task Search(string text)
        {
            filter.Text = text;
            await Idle(shell);
            if (!shell.Page.IsAncestorOf(filter) || shell.SearchField.Text.Length != 0)
                throw new TestFailure("A local settings query changed the library search.");
        }
        await Search("dANmu_API");
        Require(shell, "配置服务");
        await Search("多源 聚合");
        Require(shell, "配置服务");
        foreach (string removed in new[] { "播放窗口置顶", "片名艺术字", "海报宽度" })
        {
            await Search(removed);
            Require(shell, "没有匹配的设置");
        }
        await Search("延迟跳过");
        Require(shell, "跳过片头片尾");
        var mode = Descendants<ComboBox>(shell.Page).Single();
        int initial = mode.SelectedIndex;
        foreach (var (label, expected) in new[] { ("延迟跳过", SkipMode.Delayed), ("自动跳过", SkipMode.Auto),
            ("关闭", SkipMode.Off), ("仅提示", SkipMode.Prompt) })
        {
            mode.SelectedItem = label;
            if (mode.SelectedItem as string != label || new SettingsStore(path).Value.Player.Skip != expected)
                throw new TestFailure($"Wrong persisted skip mode for {label}.");
        }
        mode.SelectedIndex = initial;
        await Search("高码率优先");
        Require(shell, "版本选择偏好");
        await Search("缓存");
        Require(shell, "海报缓存");
        Require(shell, "读取缓存上限");
        var caret = filter.GetRectFromCharacterIndex(0);
        if (caret.IsEmpty || caret.Top < 0 || caret.Bottom > filter.ActualHeight + 1 || caret.X > 8)
            throw new TestFailure($"The settings filter clips or displaces entered text ({caret}).");
        await CaptureAsync(shell, "settings-filter", 0);

        await Search("字幕 第二字幕位置");
        var slider = Descendants<Slider>(shell.Page).Single();
        double before = slider.Value;
        slider.Value = 27;
        await Search("无此设置项");
        Require(shell, "没有匹配的设置");
        await Search("第二字幕位置");
        if (Descendants<Slider>(shell.Page).Single().Value != 27 ||
            new SettingsStore(path).Value.Player.SecondarySubtitlePosition != 27)
            throw new TestFailure("A setting changed from a search result was lost.");
        slider.Value = before;
        await ClickAsync(shell, "清除设置查找");
        CheckTabs("弹幕");
        Require(shell, "滚动时长");
        await InvokeAsync(shell, shell.BackButton);
        if (shell.Page.Episodes == null) throw new TestFailure("Settings tabs polluted Back history.");
        await InvokeAsync(shell, shell.NextButton);
        CheckTabs("弹幕");
        Console.WriteLine("PASS  Eight settings categories, reduced catalog, skip persistence, narrow layout, editable search and history.");
        await VerifyDanmuSourcesAsync(shell, path);
    }

    private static async Task VerifyDanmuSourcesAsync(MainWindow shell, string path)
    {
        const string first = "https://primary.invalid/private-path", second = "https://second.invalid/other-key";
        const string edited = "https://second.invalid/edited-key";
        using var offscreen = new OffscreenSheets();
        async Task EditAsync(Func<Sheet, Task> work)
        {
            var open = FindButtons(shell.Page, "配置服务").Single();
            var pending = shell.Dispatcher.InvokeAsync(() => Fire(open)).Task;
            Sheet? Active() => shell.OwnedWindows.OfType<Sheet>().SingleOrDefault(s => s.IsVisible);
            try
            {
                await Until(() => Active() != null);
                var sheet = Active()!;
                if (!OffscreenSheets.Hidden(sheet)) throw new TestFailure("The source editor left the test desktop.");
                sheet.UpdateLayout();
                await work(sheet);
            }
            finally
            {
                Active()?.Close();
                await pending.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        static TextBox[] Fields(Sheet sheet) => Descendants<TextBox>(sheet.Body)
            .Where(p => AutomationProperties.GetName(p).StartsWith("danmu_api 服务地址", StringComparison.Ordinal)).ToArray();
        static void Click(Sheet sheet, string name)
        {
            Fire(FindButtons(sheet, name).Single());
            if (sheet.IsVisible) sheet.UpdateLayout();
        }
        await EditAsync(sheet =>
        {
            Fields(sheet).Single().Text = first;
            Click(sheet, "添加服务");
            var next = Fields(sheet)[1];
            next.Text = "file:///private-path";
            Click(sheet, "保存");
            if (!sheet.IsVisible || new SettingsStore(path).Value.Danmaku.ApiAddresses.Length != 0 ||
                !Descendants<TextBlock>(sheet).Any(t => t.Text.Contains("来源 2 的地址无效")))
                throw new TestFailure("Invalid source partially saved or the failing row was not identified.");
            next.Text = second;
            Click(sheet, "添加服务");
            Fields(sheet)[2].Text = first + "/api/v2/";
            Click(sheet, "保存");
            return Task.CompletedTask;
        });
        if (new SettingsStore(path).Value.Danmaku.ApiAddresses is not [first, second])
            throw new TestFailure("Duplicate address or ordering in the persisted service list.");
        await EditAsync(async sheet =>
        {
            var fields = Fields(sheet);
            if (fields.Select(p => p.Text).ToArray() is not [first, second] ||
                fields.Any(p => !p.IsVisible || !p.IsEnabled || p.IsReadOnly))
                throw new TestFailure("Both saved service addresses must be visible and editable in full.");
            if (Descendants<TextBlock>(sheet).Any(t => t.Text.Contains("private-path") || t.Text.Contains("other-key")))
                throw new TestFailure("A service path was repeated outside the address editors.");
            await CaptureAsync(sheet, "settings-sources", 0);
            for (int i = 2; i < DanmuApi.MaxSources; i++) Click(sheet, "添加服务");
            if (Fields(sheet).Length != DanmuApi.MaxSources || FindButtons(sheet, "添加服务").Any())
                throw new TestFailure("Source limit was not enforced.");
            Click(sheet, "移除来源 1");
            if (Fields(sheet)[0].Text != second || !FindButtons(sheet, "添加服务").Any())
                throw new TestFailure("Removal did not shift the remaining services.");
            Fields(sheet)[0].Text = edited;
            Click(sheet, "取消");
        });
        await EditAsync(sheet =>
        {
            var fields = Fields(sheet);
            if (fields.Select(p => p.Text).ToArray() is not [first, second])
                throw new TestFailure("Cancelling the source editor changed the active settings.");
            fields[1].Text = edited;
            Click(sheet, "移除来源 1");
            Click(sheet, "保存");
            return Task.CompletedTask;
        });
        if (new SettingsStore(path).Value.Danmaku.ApiAddresses is not [edited])
            throw new TestFailure("The service edit or removal did not persist.");
        Console.WriteLine("PASS  Read, edit, validate, deduplicate, remove and cancel multiple danmu_api sources.");
    }
}
