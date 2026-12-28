using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

internal static partial class Program
{
    private static T SpeechControl<T>(DependencyObject root, string name) where T : FrameworkElement =>
        Descendants<T>(root).SingleOrDefault(c => AutomationProperties.GetName(c) == name)
        ?? throw new TestFailure($"Missing speech setting '{name}'.");

    private static async Task SpeechSettingsChecksAsync()
    {
        var root = Directory.CreateTempSubdirectory("LovisPlayer-speech-settings-");
        using var sheets = new OffscreenSheets();
        try
        {
            // Start with no model, media, source or API configuration. Each pass reopens
            // the encrypted profile with a new desktop service and a fresh WPF shell.
            for (int pass = 0; pass < 3; pass++)
            {
                using var app = new PlayerServices(root.FullName);
                if (app.Store.LoadWarning != null || app.Settings.History.Count != 0)
                    throw new TestFailure("Unexpected speech profile warning or history.");
                if (pass == 0 && app.Settings.SpeechRecognition is not
                    { Model: "", Language: "", CpuOnly: false, CacheResults: false, PreferPlaybackAudio: false })
                    throw new TestFailure("New profiles should not opt into audio capture or caching.");
                var shell = new MainWindow(app) { Width = 960, Height = 740 };
                OffscreenSheets.HideFromDesktop(shell);
                try
                {
                    shell.Show();
                    await Idle(shell);
                    await ClickAsync(shell, "设置");
                    await ClickAsync(shell, "音轨与字幕");
                    Require(shell, "语音识别");
                    var page = shell.Page;
                    var model = SpeechControl<ComboBox>(page, "语音模型");
                    var language = SpeechControl<ComboBox>(page, "识别语言");
                    int expectedModel = pass switch { 0 => 1, 1 => 0, _ => 2 };
                    int expectedLanguage = pass switch { 0 => 0, 1 => 2, _ => 3 };
                    if (!model.IsVisible || !language.IsVisible || !model.IsEnabled || !language.IsEnabled ||
                        model.SelectedIndex != expectedModel || language.SelectedIndex != expectedLanguage ||
                        model.Items.Count != CaptionModels.All.Count)
                        throw new TestFailure($"Unexpected speech model or language on settings pass {pass}.");

                    foreach (string name in new[] { "仅使用 CPU", "缓存识别结果", "直接识别播放声音" })
                    {
                        var toggle = SpeechControl<CheckBox>(page, name);
                        if (!toggle.IsVisible || !toggle.IsEnabled || toggle.IsChecked != (pass > 0))
                            throw new TestFailure($"Unexpected '{name}' switch on settings pass {pass}.");
                        if (pass != 0) continue;
                        if (UIElementAutomationPeer.CreatePeerForElement(toggle)?.GetPattern(PatternInterface.Toggle)
                            is not IToggleProvider provider)
                            throw new TestFailure($"Inaccessible speech switch '{name}'.");
                        provider.Toggle();
                        await Idle(shell);
                    }
                    if (pass == 0)
                    {
                        model.SelectedIndex = 0;
                        language.SelectedIndex = 2;
                        await Idle(shell);
                        await AccountFlowTests.DialogAsync(shell, FindButtons(page, "管理模型").Single(),
                            "管理语音模型", sheet =>
                            {
                                if (SpeechControl<ComboBox>(sheet.Body, "语音模型").SelectedIndex != 0 ||
                                    !SpeechControl<Button>(sheet.Body, "下载模型").IsEnabled ||
                                    !SpeechControl<Button>(sheet.Body, "导入本地模型").IsEnabled ||
                                    SpeechControl<Button>(sheet.Body, "移除模型").IsEnabled)
                                    throw new TestFailure("Model management did not show the selected, uninstalled model.");
                                Fire(FindButtons(sheet, "关闭").Single());
                                return Task.CompletedTask;
                            });
                        CheckSavedSpeech(root.FullName, "tiny", "en");
                    }
                    if (pass == 1) await CheckSpeechDrawerAsync(app);
                }
                finally { shell.Close(); }
            }
            if (Directory.EnumerateFiles(root.FullName, "ggml-*", SearchOption.AllDirectories).Any())
                throw new TestFailure("Changing preferences installed a speech model.");
            Console.WriteLine("PASS  Speech settings, model dialog, player preferences, restart and opt-in defaults.");
        }
        finally { root.Delete(recursive: true); }
    }

    private static void CheckSavedSpeech(string directory, string model, string language)
    {
        var saved = new SettingsStore(directory);
        var preferences = saved.Value.SpeechRecognition;
        if (saved.LoadWarning != null || preferences.Model != model || preferences.Language != language ||
            !preferences.CacheResults || !preferences.CpuOnly || !preferences.PreferPlaybackAudio)
            throw new TestFailure("The selected speech preferences were not saved immediately.");
    }

    private static async Task CheckSpeechDrawerAsync(PlayerServices app)
    {
        // Showing PlayerWindow would start mpv and open a media item. Exercise its real
        // per-item reset and drawer on the dispatcher without creating a playback HWND.
        var player = new PlayerWindow(app, [new PlayItem("Speech preferences", "")], 0);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        void CheckIdle()
        {
            foreach (string name in new[] { "_mpv", "_speechSession", "_speechOperation", "_speechTranslationOptions", "_speechTranslation" })
            {
                var field = typeof(PlayerWindow).GetField(name, flags) ?? throw new TestFailure($"Missing state field {name}.");
                if (field.GetValue(player) != null)
                    throw new TestFailure("Opening speech preferences started playback, recognition or translation.");
            }
        }
        try
        {
            CheckIdle();
            typeof(PlayerWindow).GetMethod("ResetSpeech", flags)!.Invoke(player, null);
            typeof(PlayerWindow).GetMethod("PanelFor", flags)!.Invoke(player, ["speech"]);
            var ui = Application.Current.Windows.OfType<PlayerOverlay>().Single();
            var drawer = ui.DrawerItems;
            var model = SpeechControl<ComboBox>(drawer, "语音模型");
            var language = SpeechControl<ComboBox>(drawer, "识别语言");
            if (model.SelectedIndex != 0 || language.SelectedIndex != 2 ||
                SpeechControl<CheckBox>(drawer, "仅使用 CPU").IsChecked != true)
                throw new TestFailure("Playback did not inherit the selected speech preferences.");
            if (SpeechControl<Button>(drawer, "下载模型并开启").IsEnabled ||
                SpeechControl<CheckBox>(drawer, "直接识别播放声音") is not { IsChecked: true, IsEnabled: false })
                throw new TestFailure("A player without an audio track must not offer to start recognition.");
            CheckIdle();
            language.SelectedIndex = 3;
            SpeechControl<ComboBox>(drawer, "语音模型").SelectedIndex = 2;
            CheckSavedSpeech(app.Store.DirectoryPath, "small", "ja");
            CheckIdle();
        }
        finally
        {
            player.Close();
            await Until(() => !Application.Current.Windows.OfType<PlayerWindow>().Any() &&
                !Application.Current.Windows.OfType<PlayerOverlay>().Any());
        }
    }
}
