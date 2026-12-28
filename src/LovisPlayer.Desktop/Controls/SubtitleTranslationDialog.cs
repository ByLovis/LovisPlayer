using System.Windows.Automation;

namespace LovisPlayer.Desktop.Controls;

internal static class SubtitleTranslationDialog
{
    private static readonly (string Code, string Name)[] Languages =
    [
        ("zh-CN", "简体中文"), ("zh-TW", "繁體中文"), ("en", "English"), ("ja", "日本語"), ("ko", "한국어"),
        ("fr", "Français"), ("de", "Deutsch"), ("es", "Español"), ("pt-BR", "Português (Brasil)"),
        ("it", "Italiano"), ("ru", "Русский"), ("ar", "العربية"), ("th", "ไทย"), ("vi", "Tiếng Việt")
    ];

    internal static string UiLanguage(FrameworkElement owner) => owner.Language.GetEquivalentCulture().Name;

    internal static string LanguageName(string language) =>
        Languages.FirstOrDefault(item => item.Code.Equals(language, StringComparison.OrdinalIgnoreCase)).Name ?? language;

    public static Sheet Create(Window owner, PlayerServices app)
    {
        var current = app.Settings.SubtitleTranslation;
        var dialog = new Sheet(owner, "AI 字幕翻译", 520);
        string uiLanguage = UiLanguage(owner);
        var endpoint = Field(current.Configured ? current.Endpoint : SubtitleTranslationOptions.OpenAiBase, "翻译接口地址");
        endpoint.MaxLength = 2048;
        var password = new PasswordBox { MaxLength = 4096, Password = current.ApiKey };
        bool keyEdited = false;
        password.PasswordChanged += (_, _) => keyEdited = true;
        var model = Field(current.Model, "翻译模型");
        model.MaxLength = 160;
        dialog.Body.Children.Add(Labeled("翻译接口地址", endpoint,
            "使用兼容 OpenAI 的基础地址或完整的 /chat/completions 地址。清空地址并保存可停用服务。"));
        string keyHint = SubtitleTranslationOptions.HasOpenAiKey
            ? "已检测到 OPENAI_API_KEY，仅在 OpenAI 官方接口留空时使用。"
            : "仅 OpenAI 官方接口可在留空时读取 OPENAI_API_KEY。";
        dialog.Body.Children.Add(Labeled("API 密钥", password, "手动填写的密钥由当前 Windows 账号加密保存。" + keyHint));
        dialog.Body.Children.Add(Labeled("翻译模型", model));

        int language = Array.FindIndex(Languages, item => item.Code == current.TargetLanguage);
        int other = Languages.Length + 1;
        int index = current.TargetLanguage.Length == 0 ? 0 : language >= 0 ? language + 1 : other;
        var custom = Field(index == other ? current.TargetLanguage : "", "自定义语言名称或代码");
        custom.MaxLength = 64;
        custom.Visibility = index == other ? Visibility.Visible : Visibility.Collapsed;
        var choices = Choices(Languages.Select(item => item.Name).Prepend($"跟随界面（{LanguageName(uiLanguage)}）")
            .Append("自定义语言…"), index, i => custom.Visibility = i == other ? Visibility.Visible : Visibility.Collapsed);
        dialog.Body.Children.Add(Labeled("目标语言", choices));
        dialog.Body.Children.Add(custom.Space(top: 8));

        const string contextLabel = "附带 Emby 片名、季集号、简介和同剧译名";
        var context = Switch(current.IncludeContext, _ => { });
        AutomationProperties.SetName(context, contextLabel);
        dialog.Body.Children.Add(Sides(Txt(contextLabel, 14, "Body"), context).Space(top: 16));
        dialog.Hint("上述背景仅用于影片的文字字幕。另行开启「AI 翻译识别字幕」后，会向此服务分批发送识别文字。翻译可能产生费用，不发送音视频或文件名。");

        SubtitleTranslationOptions Read()
        {
            string target = choices.SelectedIndex switch
            {
                0 => "",
                int i when i == other => custom.Text.Trim(),
                int i => Languages[i - 1].Code
            };
            if (choices.SelectedIndex == other && target.Length == 0) throw new ArgumentException("请填写目标语言。");
            var options = new SubtitleTranslationOptions
            {
                Endpoint = endpoint.Text.Trim(),
                ApiKey = password.Password.Trim(),
                Model = model.Text.Trim(),
                TargetLanguage = target,
                IncludeContext = context.IsChecked == true
            };
            options.Validate();
            if (!keyEdited && current.ApiKey.Length > 0 && !Endpoints.SameOrigin(current.ChatEndpoint(), options.ChatEndpoint()))
                throw new ArgumentException("服务地址已更换，请重新填写新服务的密钥。");
            return options;
        }

        var status = Txt("使用一句示例台词测试接口。", 12.5, "Muted", wrap: true);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var test = Btn("测试翻译", () => { }, "SoftAction");
        dialog.Body.Children.Add(Sides(status.Space(right: 12), test).Space(top: 14));
        test.Click += async (_, _) =>
        {
            var ct = dialog.Token;
            try
            {
                var options = Read();
                dialog.Body.IsEnabled = false;
                status.Foreground = ColorOf("Muted");
                status.Text = "正在测试…";
                var result = await app.Translator.TranslateAsync(options, uiLanguage,
                    [new(0, 3000, "Let's meet at the station at noon.")], null, null, ct);
                status.Text = "测试成功 · " + result.Lines[0];
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                status.Foreground = ColorOf("Danger");
                status.Text = Failure(ex);
            }
            finally { if (!ct.IsCancellationRequested) dialog.Body.IsEnabled = true; }
        };
        dialog.Submit("保存", _ =>
        {
            app.Settings.SubtitleTranslation = string.IsNullOrWhiteSpace(endpoint.Text) ? new() : Read();
            app.Save();
            return Task.CompletedTask;
        });
        return dialog;
    }
}
