using System.Windows.Automation;

namespace LovisPlayer.Desktop;

internal sealed partial class PlayerWindow
{
    private bool _speechTranslationOnly, _speechTranslationFailed;
    private string _speechTranslationNote = "";
    private TextBlock? _speechTranslationStatus, _speechText, _speechTranslatedText;
    private Border? _speechBox;
    private (double Width, double Height, double Scale, double Reserved, bool Top, bool Hud, bool Translated, bool Dual)? _speechLayout;

    private void SpeechTranslationControls()
    {
        void Configure()
        {
            if (_translation != null)
            {
                Message("请等影片字幕翻译完成后再修改配置。");
                return;
            }
            var dialog = SubtitleTranslationDialog.Create(_ui, _app);
            if (Prompt(dialog.ShowDialog) == true) OnSpeechTranslationConfigured();
        }

        _speechTranslationStatus = null;
        var options = _app.Settings.SubtitleTranslation;
        if (!options.Configured)
        {
            Option("配置 AI 字幕翻译", false, Configure, Glyph.Settings).Space(top: 8);
            return;
        }

        bool enabled = SpeechTranslationEnabled;
        string target = SubtitleTranslationDialog.LanguageName(options.Target(SubtitleTranslationDialog.UiLanguage(this)));
        string service = Uri.TryCreate(options.Endpoint, UriKind.Absolute, out var endpoint) && endpoint.Host.Length > 0
            ? endpoint.IdnHost : "已配置的翻译服务";
        string notice = $"仅本片生效 · 译为{target}\n识别文字会发至 {service}，可能收费。音频留在本机。";
        var toggle = Switch(enabled, SetSpeechTranslation);
        toggle.IsEnabled = !_closing && !_loading && !_error && _itemLife != null;
        AutomationProperties.SetName(toggle, "实时字幕翻译");
        AutomationProperties.SetHelpText(toggle, notice);
        var config = Symbol(Glyph.Settings, "配置翻译", Configure, 14);
        Add(Sides(Row(Txt("AI 翻译识别字幕", 14, "Body", true), config.Space(left: 6)), toggle).Space(top: 8));
        Add(Txt(notice, 12.5, "Muted", wrap: true).Space(top: 3));

        if (enabled)
        {
            var display = Choices(["双语显示", "仅显示译文"], _speechTranslationOnly ? 1 : 0, index =>
            {
                _speechTranslationOnly = index == 1;
                DrawSpeech(_speechText?.Text, _speechTranslatedText?.Text);
            }, 144);
            AutomationProperties.SetName(display, "实时字幕显示方式");
            AutomationProperties.SetHelpText(display, "译文未就绪时先显示原文。");
            Add(Sides(Txt("显示方式", 14, "Body"), display).Space(top: 8));
        }
        if (!enabled && !_speechTranslationFailed) return;
        _speechTranslationStatus = Txt("", 12.5, "Muted", wrap: true);
        AutomationProperties.SetName(_speechTranslationStatus, "实时字幕翻译状态");
        AutomationProperties.SetLiveSetting(_speechTranslationStatus, AutomationLiveSetting.Polite);
        Add(_speechTranslationStatus.Space(top: 8));
        SpeechTranslationStatus(_speechTranslationNote, _speechTranslationFailed);
    }

    private void SpeechTranslationStatus(string text, bool failed = false)
    {
        _speechTranslationNote = text;
        _speechTranslationFailed = failed;
        if (_panel != "speech" || _speechTranslationStatus == null) return;
        _speechTranslationStatus.Foreground = ColorOf(failed ? "Danger" : "Muted");
        _speechTranslationStatus.Text = text.Length > 0 ? text :
            _speechOperation == null ? "开启实时字幕后开始翻译。" : "等待识别结果…";
    }

    private void ResetSpeechView()
    {
        _speechTranslationOnly = false;
        _speechTranslationNote = "";
        _speechTranslationFailed = false;
        _speechTranslationStatus = null;
        ShowSpeech(null);
    }

    private void ShowSpeech(string? text) => DrawSpeech(text, null);

    // Keep both lines in one hit-test-transparent overlay, independent of mpv's subtitle tracks.
    private void DrawSpeech(string? text, string? translation)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            if (_speechBox == null || _speechBox.Visibility == Visibility.Collapsed) return;
            _speechBox.Visibility = Visibility.Collapsed;
            _speechText!.Text = _speechTranslatedText!.Text = "";
            return;
        }
        if (_speechBox == null)
        {
            _speechText = Txt("", 24, "#FFFFFF", true, wrap: true);
            _speechTranslatedText = Txt("", 24, "#F6F8F9", true, wrap: true);
            _speechText.TextAlignment = _speechTranslatedText.TextAlignment = TextAlignment.Center;
            AutomationProperties.SetName(_speechText, "实时字幕文本");
            AutomationProperties.SetName(_speechTranslatedText, "实时字幕译文");
            _speechBox = new Border
            {
                IsHitTestVisible = false,
                Child = Column(_speechTranslatedText, _speechText),
                Background = ColorOf("#B0000000"),
                Padding = new(12, 4, 12, 5),
                CornerRadius = new(6),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            _ui.LayerRoot.Children.Insert(_ui.LayerRoot.Children.IndexOf(_ui.HudChrome), _speechBox);
        }

        // Fall back to the timed source line whenever its translation isn't ready.
        bool translated = SpeechTranslationEnabled && !string.IsNullOrWhiteSpace(translation);
        bool dual = translated && !_speechTranslationOnly;
        string result = translated ? translation! : "";
        if (_speechText!.Text != text) _speechText.Text = text;
        if (_speechTranslatedText!.Text != result) _speechTranslatedText.Text = result;
        _speechBox.Visibility = Visibility.Visible;

        bool top = SubtitlesEnabled && State.Tracks.Any(t => t.Type == "sub" && t.Selected);
        double height = _ui.ActualHeight, width = _ui.ActualWidth, scale = Settings.SubtitleScale;
        bool hud = _ui.Bottom.IsVisible;
        // Centre the subtitles in the visible part of the video while a drawer is open.
        double reserved = _ui.Drawer.IsVisible ? _ui.Drawer.Width + _ui.Drawer.Margin.Right : 0;
        if (width - reserved < 160) reserved = 0;
        var layout = (width, height, scale, reserved, top, hud, translated, dual);
        if (_speechLayout == layout) return;
        _speechLayout = layout;
        double inset = hud ? Math.Min(height * .30, top ? 82 : 125) : height * .07;
        _speechBox.VerticalAlignment = top ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        _speechBox.Margin = new(16, top ? inset : 0, reserved + 16, top ? 0 : inset);
        _speechBox.MaxWidth = Math.Max(48, (width - reserved) * .86);
        double size = Math.Clamp(height * .044 * scale, 15, 64);
        _speechTranslatedText.Visibility = translated ? Visibility.Visible : Visibility.Collapsed;
        _speechTranslatedText.FontSize = size;
        _speechTranslatedText.MaxHeight = Math.Max(28, height * (dual ? .24 : .40));
        _speechText.Visibility = translated && !dual ? Visibility.Collapsed : Visibility.Visible;
        _speechText.Foreground = ColorOf(dual ? "#FFED34" : "#FFFFFF");
        _speechText.FontSize = dual ? Math.Max(13, size * .74) : size;
        _speechText.MaxHeight = Math.Max(24, height * (dual ? .18 : .40));
    }
}
