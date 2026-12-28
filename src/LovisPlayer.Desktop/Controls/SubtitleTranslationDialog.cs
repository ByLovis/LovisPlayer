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
        dialog.Body.Children.Add(Labeled("翻译接口地址", endpoint,
            "使用兼容 OpenAI 的基础地址或完整的 /chat/completions 地址。清空地址并保存可停用服务。"));
        string keyHint = SubtitleTranslationOptions.HasOpenAiKey
            ? "已检测到 OPENAI_API_KEY，仅在 OpenAI 官方接口留空时使用。"
            : "仅 OpenAI 官方接口可在留空时读取 OPENAI_API_KEY。";
        dialog.Body.Children.Add(Labeled("API 密钥", password, "手动填写的密钥由当前 Windows 账号加密保存。" + keyHint));

        SubtitleTranslationOptions Validate(SubtitleTranslationOptions options)
        {
            options.Validate();
            if (!keyEdited && current.ApiKey.Length > 0 && !Endpoints.SameOrigin(current.ChatEndpoint(), options.ChatEndpoint()))
                throw new ArgumentException("服务地址已更换，请重新填写新服务的密钥。");
            return options;
        }
        var selectedModel = AddModelPicker(dialog, app, endpoint, password, current.Model,
            () => Validate(new() { Endpoint = endpoint.Text.Trim(), ApiKey = password.Password.Trim() }));

        int language = Array.FindIndex(Languages, item => item.Code == current.TargetLanguage);
        int other = Languages.Length + 1;
        int index = current.TargetLanguage.Length == 0 ? 0 : language >= 0 ? language + 1 : other;
        var custom = Field(index == other ? current.TargetLanguage : "", "自定义语言名称或代码");
        custom.MaxLength = 64;
        custom.Visibility = index == other ? Visibility.Visible : Visibility.Collapsed;
        var choices = Choices(Languages.Select(item => item.Name).Prepend($"跟随界面（{LanguageName(uiLanguage)}）")
            .Append("自定义语言…"), index, i => custom.Visibility = i == other ? Visibility.Visible : Visibility.Collapsed);
        var concurrency = Choices(Enumerable.Range(1, 6).Select(i => i == 1 ? "1 · 串行" : $"{i} 路"),
            Math.Clamp(current.Concurrency, 1, 6) - 1, _ => { }, 144);
        concurrency.ToolTip = "已有字幕和识别字幕共用此上限。并发越多，请求越密集。遇到限流可调低。";
        dialog.Body.Children.Add(Sides(Labeled("目标语言", choices.Space(right: 12)), Labeled("字幕翻译并发数", concurrency)));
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
            return Validate(new()
            {
                Endpoint = endpoint.Text.Trim(),
                ApiKey = password.Password.Trim(),
                Model = selectedModel(),
                TargetLanguage = target,
                Concurrency = concurrency.SelectedIndex + 1,
                IncludeContext = context.IsChecked == true
            });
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

    // A provider may implement chat completions but not model discovery. Manual
    // input remains available even when the model is absent from its catalogue.
    private static Func<string> AddModelPicker(Sheet dialog, PlayerServices app, TextBox endpoint,
        PasswordBox password, string initial, Func<SubtitleTranslationOptions> connection)
    {
        var manual = Field(initial, "翻译模型");
        manual.MaxLength = 160;
        var list = new ComboBox { Visibility = Visibility.Collapsed };
        AutomationProperties.SetName(list, "模型列表");
        var load = Btn("获取列表", () => { }, "SoftAction");
        load.MinWidth = 100;
        load.VerticalAlignment = VerticalAlignment.Top;
        load.ToolTip = "从填写的接口获取模型列表，不发送字幕。";
        var note = Txt("", 12, "Muted", wrap: true);
        note.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(note, AutomationLiveSetting.Polite);
        var input = Column(list, manual);
        dialog.Body.Children.Add(Labeled("翻译模型", Column(Sides(input, load.Space(left: 8)), note.Space(top: 4))));

        CancellationTokenSource? pending = null;
        string[] models = [];
        bool FromList() => list.SelectedIndex >= 0 && list.SelectedIndex < models.Length;
        string Selected() => FromList() ? models[list.SelectedIndex] : manual.Text.Trim();
        list.SelectionChanged += (_, _) =>
        {
            manual.Visibility = FromList() ? Visibility.Collapsed : Visibility.Visible;
            manual.Margin = new(0, list.IsVisible ? 8 : 0, 0, 0);
            list.ToolTip = FromList() ? Selected() : null;
        };

        void Reset()
        {
            pending?.Cancel();
            pending = null;
            if (FromList()) manual.Text = Selected();
            list.Visibility = note.Visibility = Visibility.Collapsed;
            list.ItemsSource = null;
            models = [];
            manual.Visibility = Visibility.Visible;
            manual.Margin = new(0);
            load.Content = "获取列表";
            AutomationProperties.SetName(load, "获取列表");
            load.IsEnabled = true;
        }
        endpoint.TextChanged += (_, _) => Reset();
        password.PasswordChanged += (_, _) => Reset();
        load.Click += async (_, _) =>
        {
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(dialog.Token);
            pending = operation;
            load.IsEnabled = false;
            load.Content = "获取中…";
            note.Visibility = Visibility.Collapsed;
            long start = Environment.TickCount64;
            app.Log.Write(DiagnosticEvent.ModelListRequested);
            try
            {
                var names = await app.SubtitleModels.GetAsync(connection(), operation.Token);
                if (operation.IsCancellationRequested) return;
                app.Log.Write(DiagnosticEvent.ModelListLoaded, count: names.Length, elapsedMs: Environment.TickCount64 - start);
                string selected = Selected();
                models = names;
                list.ItemsSource = names.Append("自定义名称…").ToArray();
                list.Visibility = Visibility.Visible;
                int index = Array.IndexOf(names, selected);
                if (index < 0) manual.Text = selected;
                list.SelectedIndex = index < 0 ? names.Length : index;
                note.Foreground = ColorOf("Muted");
                note.Text = $"已获取 {names.Length} 个模型，请选择支持 Chat Completions 的模型。";
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (operation.IsCancellationRequested) return;
                app.Log.Write(DiagnosticEvent.ModelListError, elapsedMs: Environment.TickCount64 - start, error: error);
                note.Foreground = ColorOf("Danger");
                note.Text = Failure(error);
            }
            finally
            {
                if (pending == operation && !operation.IsCancellationRequested)
                {
                    pending = null;
                    string label = models.Length == 0 ? "获取列表" : "刷新列表";
                    load.Content = label;
                    AutomationProperties.SetName(load, label);
                    load.IsEnabled = true;
                    note.Visibility = Visibility.Visible;
                }
            }
        };
        return Selected;
    }
}
