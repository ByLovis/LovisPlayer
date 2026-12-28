using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Services;
using LovisPlayer.Playback;

namespace LovisPlayer.UiTests;

/// <summary>Opt-in. Use the multilingual Tiny model and a local speech fixture with a silent tail.</summary>
internal static class LiveCaptionTests
{
    public static async Task RunAsync(string modelPath, string mediaPath, string expected)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expected);
        var root = Directory.CreateTempSubdirectory("LovisPlayer-live-captions-");
        try
        {
            var translation = new Program.TranslationFixture { Translation = "欢迎来到科学博物馆。" };
            using var app = new PlayerServices(root.FullName, new HttpClient(new LibraryHandler()), translationHttp: new(translation));
            app.Settings.Player = new PlaybackOptions { Mute = true, Volume = 0, Resume = false, AutoNext = false };
            app.Settings.SubtitleTranslation = new() { Endpoint = "https://translations.invalid/v1", ApiKey = "fixture-key" };
            app.Settings.KeepHistory = app.Settings.ReportProgress = app.Settings.Danmaku.Enabled = false;
            var models = Directory.CreateDirectory(Path.Combine(app.Store.DirectoryPath, "speech-models"));
            File.Copy(modelPath, Path.Combine(models.FullName, "ggml-tiny.bin"));
            // Isolate the video from unrelated sidecars and leave the supplied fixture untouched.
            string clip = Path.Combine(root.FullName, "private-file-speech" + Path.GetExtension(mediaPath));
            File.Copy(mediaPath, clip);
            var player = new PlayerWindow(app, [PlayItem.Direct(clip)], 0)
            {
                Width = 1080,
                Height = 690,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000,
                ShowActivated = false,
                ShowInTaskbar = false
            };
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.Closed += (_, _) => closed.TrySetResult();
            player.Show();
            try { await ExerciseAsync(player, expected, translation); }
            finally
            {
                if (!closed.Task.IsCompleted) player.Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
            await StreamingAsync(modelPath, clip, expected, app, translation);
        }
        finally { root.Delete(recursive: true); }
    }

    // Supply the process-audio callback with a known waveform. Never open a
    // microphone, unmute the computer or record the user's audio during tests.
    private static async Task StreamingAsync(string modelPath, string clip, string expected,
        PlayerServices app, Program.TranslationFixture translation)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = timeout.Token;
        float[] audio = await CaptionAudio.ReadAsync(clip, 1, null, 0, 3.5, ct);
        Array.Resize(ref audio, 56000);
        var state = new PlaybackSnapshot { Started = true, Volume = 65 };
        var track = new PlaybackTrack(1, "audio", "", "en", "aac", true, false, null);
        var session = new CaptionSession(track, true, _ => { });
        var request = translation.SpeechRequest = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var live = new CaptionTranslation(app.Translator, app.Settings.SubtitleTranslation, "zh-CN", (_, _) => { }, ct);
        session.Update(state, false, 0);
        using var decoder = new CaptionRecognizer(CaptionModels.All[0], Path.GetFullPath(modelPath), "en", false);
        var read = session.ListenAsync(decoder, ct, (publish, stop) =>
        {
            publish(audio);
            return Task.Delay(Timeout.Infinite, stop);
        });
        try
        {
            while (!read.IsCompleted && session.Translated == null)
            {
                session.Update(state, false, 0, live);
                await Task.Delay(25, ct);
            }
            if (read.IsCompleted) await read;
            string? caption = session.Update(state, false, 0, live);
            if (caption?.Contains(expected, StringComparison.OrdinalIgnoreCase) != true ||
                (await request.Task.WaitAsync(ct)).Dialogue != caption || session.Translated != translation.Translation ||
                session.Update(state with { Muted = true }, false, 0, live) != null || session.Translated != null ||
                live.LiveText != null || decoder.Backend != "CPU")
                throw new InvalidOperationException("Streaming speech, translation or mute failed.");
        }
        finally
        {
            timeout.Cancel();
            try { await read; } catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
        Console.WriteLine("PASS  Streaming PCM, CPU transcription, speech translation, mute and stop.");
    }

    private static async Task ExerciseAsync(PlayerWindow player, string expected, Program.TranslationFixture translation)
    {
        var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        T? Named<T>(DependencyObject root, string name) where T : FrameworkElement =>
            Program.Descendants<T>(root).FirstOrDefault(c => AutomationProperties.GetName(c) == name);
        T InDrawer<T>(string name) where T : FrameworkElement
        {
            ui.UpdateLayout();
            return Named<T>(ui.DrawerItems, name) is { IsEnabled: true, IsVisible: true } control
                ? control : throw new InvalidOperationException($"Unavailable live caption control: {name}");
        }
        TextBlock? Caption() => Named<TextBlock>(ui.LayerRoot, "实时字幕文本");
        TextBlock? Translated() => Named<TextBlock>(ui.LayerRoot, "实时字幕译文");
        CheckBox Translate() => InDrawer<CheckBox>("实时字幕翻译");
        ComboBox Mode() => InDrawer<ComboBox>("实时字幕显示方式");
        string? Status() => Named<TextBlock>(ui.DrawerItems, "实时字幕状态")?.Text;
        string? TranslationStatus() => Named<TextBlock>(ui.DrawerItems, "实时字幕翻译状态")?.Text;
        bool Matching() => Caption() is { IsVisible: true, ActualWidth: > 0, ActualHeight: > 0 } text &&
            text.Text.Contains(expected, StringComparison.OrdinalIgnoreCase);
        bool HasTranslation() => Translated() is { IsVisible: true, ActualWidth: > 0, ActualHeight: > 0 } text &&
            text.Text == translation.Translation;
        async Task UntilAsync(Func<bool> condition, string stage)
        {
            var clock = Stopwatch.StartNew();
            while (!condition())
            {
                if (!player.IsVisible || ui.ErrorButtons.IsVisible || clock.Elapsed.TotalSeconds > 60)
                    throw new InvalidOperationException($"Live caption test failed at {stage}. Position {player.State.Position:F2}s. {Status()} {TranslationStatus()}");
                await Task.Delay(30);
            }
        }
        void Open()
        {
            player.Reveal();
            Click(ui.Subtitle);
            Click(InDrawer<Button>("实时字幕"));
        }

        await UntilAsync(() => ui.Timeline.IsEnabled && player.State.Position > .1 &&
            player.State.Tracks.Any(t => t.Type == "audio" && t.Selected), "audio startup");
        Click(ui.Toggle);
        await UntilAsync(() => player.State.Paused, "pause");
        if (player.State.Tracks.Any(t => t.Type == "sub"))
            throw new InvalidOperationException("Use a speech clip without subtitle tracks.");
        Open();
        InDrawer<ComboBox>("识别语言").SelectedIndex = 2;
        Click(InDrawer<Button>("开启实时字幕"));
        await UntilAsync(() => Status()?.Contains("已识别至", StringComparison.Ordinal) == true, "paused prefetch");
        Console.WriteLine($"  {Status()}");
        if (!player.State.Paused) throw new InvalidOperationException("Recognition resumed paused playback.");
        Click(ui.CloseDrawer);
        Click(ui.Toggle);
        await UntilAsync(() => !player.State.Paused && Matching(), "visible speech");
        Click(ui.Toggle);
        await UntilAsync(() => player.State.Paused && Matching(), "paused caption");
        Open();
        if (Translate().IsChecked != false || translation.Calls != 0 || HasTranslation())
            throw new InvalidOperationException("Local recognition used a configured translator without consent.");

        // The current window has already been recognized. Enabling translation must deliver
        // that dialogue while paused, and disabling it must cancel even a slow provider.
        var request = translation.SpeechRequest = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var block = translation.Block = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Translate().IsChecked = true;
        await UntilAsync(() => request.Task.IsCompleted, "speech translation request");
        var (dialogue, token) = await request.Task;
        if (!dialogue.Contains(expected, StringComparison.OrdinalIgnoreCase) || !Matching() || HasTranslation())
            throw new InvalidOperationException("Wrong speech was sent or the pending request obscured the original.");
        // Verify explicit cancellation well before the provider deadline.
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (token.Register(() => canceled.TrySetResult()))
        {
            Translate().IsChecked = false;
            await canceled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        translation.Block = null;
        block.TrySetResult();
        if (!Matching() || HasTranslation()) throw new InvalidOperationException("Canceling translation changed the caption.");

        translation.Fail = true;
        Translate().IsChecked = true;
        await UntilAsync(() => Translate().IsChecked == false && TranslationStatus()?.Contains("已暂停") == true,
            "translation error with retry available");
        if (!Matching() || HasTranslation() || TranslationStatus()!.Contains("fixture-key"))
            throw new InvalidOperationException("The failed provider leaked a credential or interrupted transcription.");
        translation.Fail = false;
        Translate().IsChecked = true;
        await UntilAsync(() => Matching() && HasTranslation(), "bilingual speech");
        if (Mode().SelectedIndex != 0 || !player.State.Paused || player.State.Tracks.Any(t => t.Type == "sub"))
            throw new InvalidOperationException("Translating speech changed playback, layout or subtitle tracks.");
        await Program.CaptureAsync(ui, "speech-bilingual");
        var size = (player.Width, player.Height);
        player.Width = 780;
        player.Height = 510;
        bool AnchoredToPicture()
        {
            var vp = player.State.Viewport;
            if (ui.ActualWidth > 820 || vp is not { Width: > 0, Height: > 0, PictureWidth: > 0, PictureHeight: > 0 } ||
                Caption() is not { IsVisible: true } original || Translated() is not { IsVisible: true } translated)
                return false;
            ui.UpdateLayout();
            double middle = ui.ActualWidth * (vp.Left + vp.PictureWidth * .5) / vp.Width;
            double bottom = ui.ActualHeight * (vp.Height - vp.Bottom) / vp.Height;
            double height = ui.ActualHeight * vp.PictureHeight / vp.Height;
            var upper = translated.TranslatePoint(new(translated.ActualWidth / 2, translated.ActualHeight), ui.LayerRoot);
            var lower = original.TranslatePoint(new(original.ActualWidth / 2, original.ActualHeight), ui.LayerRoot);
            return Math.Abs(upper.X - middle) < 2 && Math.Abs(lower.X - middle) < 2 &&
                upper.Y <= lower.Y - original.ActualHeight + 1 && Math.Abs(bottom - lower.Y - height * .01) < 3 &&
                Math.Abs(translated.FontSize - height * BilingualSubtitleLayout.TargetEm) < .1 &&
                Math.Abs(original.FontSize - translated.FontSize * BilingualSubtitleLayout.SourceRatio) < .1;
        }
        await UntilAsync(AnchoredToPicture, "picture-relative captions with the drawer open");
        await Program.CaptureAsync(ui, "speech-compact");
        Click(ui.CloseDrawer);
        await Task.Delay(300);
        if (!AnchoredToPicture()) throw new InvalidOperationException("Closing the drawer moved the captions.");
        Open();
        (player.Width, player.Height) = size;
        Mode().SelectedIndex = 1;
        await UntilAsync(() => Caption() is not { IsVisible: true } && HasTranslation(), "translated speech only");
        await Program.CaptureAsync(ui, "speech-translation-only");
        Mode().SelectedIndex = 0;
        await UntilAsync(() => Matching() && HasTranslation(), "restore bilingual speech");
        Click(ui.CloseDrawer);
        double speech = player.State.Position + .2;
        double silence = player.State.Duration - 1;
        ui.Timeline.Value = silence;
        await UntilAsync(() => !player.State.Seeking && Math.Abs(player.State.Position - silence) < .15 &&
            Caption() is not { IsVisible: true, Text.Length: > 0 } && !HasTranslation(), "seek to silence");
        ui.Timeline.Value = speech;
        await UntilAsync(() => !player.State.Seeking && Math.Abs(player.State.Position - speech) < .15 && Matching() && HasTranslation(),
            "seek back to speech");
        Open();
        Click(InDrawer<Button>("关闭实时字幕"));
        if (Translate().IsChecked != false) throw new InvalidOperationException("Stopping speech kept translation enabled.");
        if (ui.Drawer.IsVisible) Click(ui.CloseDrawer);
        await UntilAsync(() => Caption() is not { IsVisible: true, Text.Length: > 0 } && !HasTranslation(), "stop");
        if (!player.State.Paused || !player.State.Muted)
            throw new InvalidOperationException("Caption controls changed mute or pause.");
        Console.WriteLine("PASS  Offline whisper.cpp captions, paused prefetch, visible speech, seek, silence and stop.");
        Console.WriteLine("PASS  Recognized speech, translation opt-in, pending cancellation, bilingual and translation-only display.");
    }
}
