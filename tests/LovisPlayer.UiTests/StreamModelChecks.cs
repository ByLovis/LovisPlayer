using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using LovisPlayer.Core;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

// Explicit real-service test only. Use the supplied session, do not save settings,
// and never open a WPF popup that could be positioned on a visible desktop.
internal static class StreamModelChecks
{
    public static async Task RunAsync(PlayerServices app)
    {
        var original = app.Settings.SubtitleTranslation;
        if (original.ChatEndpoint().AbsoluteUri != SubtitleTranslationOptions.OpenAiBase + "/chat/completions" ||
            original.Model != SubtitleTranslationOptions.DefaultModel || original.ApiKey.Length != 0)
            throw new InvalidOperationException("Expected the official translation endpoint and environment credentials.");

        using var sheets = new OffscreenSheets();
        var owner = new Window { Width = 860, Height = 720 };
        OffscreenSheets.HideFromDesktop(owner);
        owner.Show();
        try
        {
            var dialog = SubtitleTranslationDialog.Create(owner, app);
            if (!OffscreenSheets.Hidden(dialog)) throw new InvalidOperationException("Expected offscreen model settings.");
            dialog.Show();
            try
            {
                dialog.UpdateLayout();
                T Named<T>(string name) where T : FrameworkElement => Program.Descendants<T>(dialog.Body)
                    .Single(c => AutomationProperties.GetName(c) == name);
                var load = Named<Button>("获取列表");
                var list = Named<ComboBox>("模型列表");
                var manual = Named<TextBox>("翻译模型");
                var concurrency = Named<ComboBox>("字幕翻译并发数");
                if (list.Items.Count != 0 || !load.IsEnabled || manual.Text != original.Model ||
                    concurrency.SelectedIndex + 1 != original.Concurrency)
                    throw new InvalidOperationException("Unexpected initial model or concurrency.");

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18));
                load.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                while (!load.IsEnabled) await Task.Delay(35, timeout.Token);
                dialog.UpdateLayout();
                int count = list.Items.Count - 1;
                int index = list.Items.IndexOf(SubtitleTranslationOptions.DefaultModel);
                if (count < 1 || !list.IsVisible || index < 0 || list.SelectedIndex != index || manual.IsVisible)
                    throw new InvalidOperationException("The provider did not return the default model in the settings list.");
                list.SelectedIndex = count;
                dialog.UpdateLayout();
                if (!manual.IsVisible) throw new InvalidOperationException("Cannot enter a custom model.");
                manual.Text = "custom-model";
                list.SelectedIndex = index;
                concurrency.SelectedIndex = concurrency.SelectedIndex == 5 ? 0 : 5;
                dialog.UpdateLayout();
                if (manual.IsVisible || list.SelectedIndex != index || concurrency.SelectedIndex < 0 ||
                    concurrency.SelectedIndex + 1 == original.Concurrency)
                    throw new InvalidOperationException("Model or concurrency selection did not change.");
                Console.WriteLine($"PASS  Live model list ({count} models), preset, manual entry and concurrency.");
            }
            finally { dialog.Close(); }
        }
        finally { owner.Close(); }
        if (!ReferenceEquals(original, app.Settings.SubtitleTranslation))
            throw new InvalidOperationException("Closing the model picker unexpectedly changed saved settings.");
    }
}
