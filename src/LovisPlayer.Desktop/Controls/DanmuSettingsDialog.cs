using System.Windows.Automation;

namespace LovisPlayer.Desktop.Controls;

internal static class DanmuSettingsDialog
{
    internal static Sheet Create(Window owner, DanmakuOptions options, Action save)
    {
        var dialog = new Sheet(owner, "danmu_api 与屏蔽词", 540);
        var sources = new DanmuSourceList(options.ApiAddresses);
        dialog.Body.Children.Add(sources.Space(top: 8));
        dialog.Hint("自动匹配会向所有来源查询片名或剧名与季集号，合并结果并去重。请只添加可信的 HTTPS 服务。");

        var allowFiles = Switch(options.AllowFileNames, _ => { });
        const string label = "允许用本地和网盘文件名匹配";
        AutomationProperties.SetName(allowFiles, label);
        dialog.Body.Children.Add(Sides(Txt(label, 14, "Body"), allowFiles).Space(top: 15));
        dialog.Hint("只发送不含目录和扩展名的文件名。网络直链需手动搜索。");

        var words = Field(options.BlockedWords, "屏蔽词");
        dialog.Body.Children.Add(Labeled("屏蔽词", words, "多个词可用逗号、分号或竖线分隔。"));
        var template = new PasswordBox { MaxLength = 4096, Password = options.UrlTemplate };
        var advanced = Labeled("Emby 兼容接口模板", template,
            "需清空 danmu_api 地址并手动启用。按模板发送 {id}、{seriesId}、{title}、{season}、{episode}。响应需为 XML 或 JSON。");
        var reveal = Btn("兼容接口设置", () =>
            advanced.Visibility = advanced.IsVisible ? Visibility.Collapsed : Visibility.Visible, "InlineAction", Glyph.Settings);
        advanced.Visibility = string.IsNullOrWhiteSpace(options.UrlTemplate) ? Visibility.Collapsed : Visibility.Visible;
        reveal.HorizontalAlignment = HorizontalAlignment.Left;
        dialog.Body.Children.Add(reveal.Space(top: 13));
        dialog.Body.Children.Add(advanced);

        // Existing template-only profiles keep working. Once an API takes priority, a formerly saved
        // template may only resume after an explicit choice, even if the user later clears the API address.
        const string legacyLabel = "启用 Emby 兼容接口";
        var hint = Txt("", 12.5, "Muted", wrap: true);
        var useLegacy = Switch(options.UseUrlTemplate && !sources.HasAddresses &&
            !string.IsNullOrWhiteSpace(options.UrlTemplate), RefreshLegacyHint);
        AutomationProperties.SetName(useLegacy, legacyLabel);
        var legacyControls = Column(Sides(Txt(legacyLabel, 14, "Body"), useLegacy), hint.Space(top: 6));
        dialog.Body.Children.Add(legacyControls.Space(top: 14));
        sources.Changed += RefreshLegacy;
        template.PasswordChanged += (_, _) => RefreshLegacy();
        RefreshLegacy();

        void RefreshLegacy()
        {
            using var previous = template.SecurePassword;
            bool available = !sources.HasAddresses && previous.Length != 0;
            if (!available) useLegacy.IsChecked = false;
            legacyControls.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
            RefreshLegacyHint(useLegacy.IsChecked == true);
        }

        void RefreshLegacyHint(bool enabled) => hint.Text = enabled
            ? "保存后将按已配置的模板向兼容接口发送 Emby 影片信息。"
            : "模板将保留并停用。开启此开关后，兼容接口才会接替 danmu_api。";

        dialog.Submit("保存", _ =>
        {
            var roots = sources.Read();
            var legacy = template.Password.Trim();
            bool enabled = roots.Length == 0 && legacy != "" && useLegacy.IsChecked == true;
            if (legacy != "" && (enabled || legacy != options.UrlTemplate))
                DanmakuLoader.BuildUri(legacy, new MediaItem { Id = "1", Name = "影片" });
            options.ApiAddresses = roots;
            options.AllowFileNames = allowFiles.IsChecked == true;
            options.UrlTemplate = legacy;
            options.UseUrlTemplate = enabled;
            options.BlockedWords = words.Text.Trim();
            save();
            return Task.CompletedTask;
        });
        return dialog;
    }
}
