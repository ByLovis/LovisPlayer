using System.Windows.Automation;
using System.Windows.Media.Effects;
using LovisPlayer.Playback;
using SubtitleLayout = LovisPlayer.Playback.BilingualSubtitleLayout;

namespace LovisPlayer.Desktop;

internal sealed partial class PlayerWindow
{
    private bool _speechTranslationOnly, _speechTranslationFailed;
    private string _speechTranslationNote = "";
    private TextBlock? _speechTranslationStatus, _speechText, _speechTranslatedText;
    private Grid? _speechBox;
    private (VideoViewport Viewport, Size Size, double Scale, int Position, bool Translated, bool Dual)? _speechLayout;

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
            var lines = Column(_speechTranslatedText, _speechText);
            lines.HorizontalAlignment = HorizontalAlignment.Center;
            _speechText.FontFamily = _speechTranslatedText.FontFamily = new FontFamily(SubtitleLayout.Font);
            TextOptions.SetTextFormattingMode(lines, TextFormattingMode.Ideal);
            // Zero offset leaves a thin, symmetric edge around the glyphs only.
            var edge = new DropShadowEffect
            {
                Color = Colors.Black,
                Opacity = .92,
                BlurRadius = 2,
                ShadowDepth = 0
            };
            edge.Freeze();
            lines.Effect = edge;
            Grid.SetRow(lines, 1);
            // Divide only the space left by the actual lines. A one-line subtitle
            // never reserves another row for a hidden or pending translation.
            _speechBox = new Grid { IsHitTestVisible = false };
            _speechBox.RowDefinitions.Add(new());
            _speechBox.RowDefinitions.Add(new() { Height = GridLength.Auto });
            _speechBox.RowDefinitions.Add(new());
            _speechBox.Children.Add(lines);
            _ui.LayerRoot.Children.Insert(_ui.LayerRoot.Children.IndexOf(_ui.HudChrome), _speechBox);
        }

        // Fall back to the timed source line whenever its translation isn't ready.
        bool translated = SpeechTranslationEnabled && !string.IsNullOrWhiteSpace(translation);
        bool dual = translated && !_speechTranslationOnly;
        string result = translated ? translation! : "";
        if (_speechText!.Text != text) _speechText.Text = text;
        if (_speechTranslatedText!.Text != result) _speechTranslatedText.Text = result;
        _speechBox.Visibility = Visibility.Visible;

        var state = State;
        var vp = state.Viewport;
        int position = SubtitlesEnabled && state.Tracks.Any(t => t.Type == "sub" && t.Selected)
            ? 1 : SubtitleLayout.Position(Settings.SubtitlePosition);
        var size = _ui.LayerRoot.RenderSize;
        double scale = Settings.SubtitleScale;
        var layout = (vp, size, scale, position, translated, dual);
        if (_speechLayout == layout) return;
        _speechLayout = layout;

        // mpv reports physical pixels. Map the visible picture into overlay DIPs
        // so neither letterboxing, the controls nor an open drawer move the text.
        double x = vp.Width > 0 && vp.PictureWidth > 0 ? size.Width / vp.Width : 0;
        double y = vp.Height > 0 && vp.PictureHeight > 0 ? size.Height / vp.Height : 0;
        double left = Math.Max(0, vp.Left * x), right = Math.Max(0, vp.Right * x);
        double top = Math.Max(0, vp.Top * y), bottom = Math.Max(0, vp.Bottom * y);
        double side = Math.Max(0, size.Width - left - right) * SubtitleLayout.HorizontalInset;
        double height = Math.Max(0, size.Height - top - bottom);
        _speechBox.Margin = new(left + side, top, right + side, bottom);
        _speechBox.RowDefinitions[0].Height = new(position, GridUnitType.Star);
        _speechBox.RowDefinitions[2].Height = new(100 - position, GridUnitType.Star);
        double font = Math.Clamp(height * SubtitleLayout.TargetEm * scale, 9, 320);
        _speechTranslatedText.Visibility = translated ? Visibility.Visible : Visibility.Collapsed;
        _speechTranslatedText.FontSize = font;
        _speechTranslatedText.MaxHeight = Math.Max(font * 1.35, height * (dual ? .24 : .40));
        _speechText.Visibility = translated && !dual ? Visibility.Collapsed : Visibility.Visible;
        _speechText.Foreground = ColorOf(dual ? "#FFED34" : "#FFFFFF");
        _speechText.FontSize = dual ? Math.Max(8, font * SubtitleLayout.SourceRatio) : font;
        _speechText.MaxHeight = Math.Max(_speechText.FontSize * 1.35, height * (dual ? .18 : .40));
    }
}
