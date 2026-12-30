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
        bool hasEnvironmentKey = SubtitleTranslationOptions.HasOpenAiKey;
        string initial = current.Configured ? current.Endpoint : hasEnvironmentKey ? SubtitleTranslationOptions.OpenAiBase : "";
        var endpoint = Field(initial, "翻译接口地址");
        endpoint.MaxLength = 2048;
        var password = new PasswordBox { MaxLength = 4096, Password = current.ApiKey };
        dialog.Body.Children.Add(Labeled("翻译接口地址", endpoint,
            "支持自建或第三方的 OpenAI 兼容接口。填写基础地址或完整的 /chat/completions 地址，清空后保存可停用。"));
        var keyHint = Txt("", 12, "Muted", wrap: true);
        dialog.Body.Children.Add(Labeled("API 密钥", password));
        dialog.Body.Children.Add(keyHint.Space(top: 4));

        Uri? Address() => SubtitleTranslationOptions.ParseChatEndpoint(endpoint.Text);
        Uri? keyOrigin = Address();
        password.PasswordChanged += (_, _) => keyOrigin = Address();
        endpoint.TextChanged += (_, _) => RefreshConnection();
        RefreshConnection();

        void RefreshConnection()
        {
            var address = Address();
            // A saved or newly entered credential belongs to one origin. This
            // also covers a change from HTTPS to HTTP on the same host.
            if (address != null && keyOrigin != null && !Endpoints.SameOrigin(keyOrigin, address))
            {
                keyOrigin = null;
                password.Clear();
            }

            string hint = "请使用所选服务的密钥。本机和局域网私有 IP 支持 HTTP。";
            if (address != null && SubtitleTranslationOptions.IsLocalService(address))
            {
                hint = "本地服务未启用鉴权时可留空。";
                if (address.Scheme == Uri.UriSchemeHttp)
                    hint += "HTTP 会明文传输字幕和密钥，请仅在可信网络中使用。";
            }
            else if (address != null && SubtitleTranslationOptions.IsOpenAiEndpoint(address))
            {
                hint = hasEnvironmentKey
                    ? "留空时使用 OPENAI_API_KEY，切换到其他服务不会发送此密钥。"
                    : "请填写服务密钥，也可通过环境变量 OPENAI_API_KEY 配置此接口。";
            }
            keyHint.Text = hint;
            AutomationProperties.SetHelpText(password, hint);
        }

        SubtitleTranslationOptions Validate(SubtitleTranslationOptions options)
        {
            options.Validate();
            if (options.ApiKey.Length > 0)
            {
                var target = options.ChatEndpoint();
                if (keyOrigin != null && !Endpoints.SameOrigin(keyOrigin, target))
                    throw new ArgumentException("服务地址已更换，请重新填写新服务的密钥。");
                keyOrigin = target;
            }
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

        const string contextLabel = "发送片名等背景信息给翻译服务";
        var context = Switch(current.IncludeContext, _ => { });
        AutomationProperties.SetName(context, contextLabel);
        dialog.Body.Children.Add(Sides(Txt(contextLabel, 14, "Body"), context).Space(top: 16));
        dialog.Hint("上述背景仅用于影片的文字字幕。开启「AI 翻译识别字幕」后，播放器会分批发送识别文字，音视频和文件名留在本机。");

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
