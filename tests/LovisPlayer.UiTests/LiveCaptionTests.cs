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
            using var app = new PlayerServices(root.FullName, new HttpClient(new LibraryHandler()));
            app.Settings.Player = new PlaybackOptions { Mute = true, Volume = 0, Resume = false, AutoNext = false };
            app.Settings.KeepHistory = app.Settings.ReportProgress = app.Settings.Danmaku.Enabled = false;
            var models = Directory.CreateDirectory(Path.Combine(app.Store.DirectoryPath, "speech-models"));
            File.Copy(modelPath, Path.Combine(models.FullName, "ggml-tiny.bin"));
            // Isolate the video from unrelated sidecars and leave the supplied fixture untouched.
            string clip = Path.Combine(root.FullName, "speech" + Path.GetExtension(mediaPath));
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
            try { await ExerciseAsync(player, expected); }
            finally
            {
                if (!closed.Task.IsCompleted) player.Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
            await StreamingAsync(modelPath, clip, expected);
        }
        finally { root.Delete(recursive: true); }
    }

    // Supply the process-audio callback with a known waveform. Never open a
    // microphone, unmute the computer or record the user's audio during tests.
    private static async Task StreamingAsync(string modelPath, string clip, string expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = timeout.Token;
        float[] audio = await CaptionAudio.ReadAsync(clip, 1, null, 0, 3.5, ct);
        Array.Resize(ref audio, 56000);
        var state = new PlaybackSnapshot { Started = true, Volume = 65 };
        var track = new PlaybackTrack(1, "audio", "", "en", "aac", true, false, null);
        var session = new CaptionSession(track, true, _ => { });
        session.Update(state, false, 0);
        using var decoder = new CaptionRecognizer(CaptionModels.All[0], Path.GetFullPath(modelPath), "en", false);
        var read = session.ListenAsync(decoder, ct, (publish, stop) =>
        {
            publish(audio);
            return Task.Delay(Timeout.Infinite, stop);
        });
        try
        {
            while (!read.IsCompleted && session.Update(state, false, 0) is not { Length: > 0 }) await Task.Delay(25, ct);
            if (read.IsCompleted) await read;
            string? caption = session.Update(state, false, 0);
            if (caption?.Contains(expected, StringComparison.OrdinalIgnoreCase) != true ||
                session.Update(state with { Muted = true }, false, 0) != null || decoder.Backend != "CPU")
                throw new InvalidOperationException("Streaming speech or mute failed. " + caption);
        }
        finally
        {
            timeout.Cancel();
            try { await read; } catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
        Console.WriteLine("PASS  Streaming PCM, CPU transcription, mute and stop.");
    }

    private static async Task ExerciseAsync(PlayerWindow player, string expected)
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
        string? Status() => Named<TextBlock>(ui.DrawerItems, "实时字幕状态")?.Text;
        bool Matching() => Caption() is { IsVisible: true, ActualWidth: > 0, ActualHeight: > 0 } text &&
            text.Text.Contains(expected, StringComparison.OrdinalIgnoreCase);
        async Task UntilAsync(Func<bool> condition, string stage)
        {
            var clock = Stopwatch.StartNew();
            while (!condition())
            {
                if (!player.IsVisible || ui.ErrorButtons.IsVisible || clock.Elapsed.TotalSeconds > 60)
                    throw new InvalidOperationException($"Live caption test failed at {stage}. Position {player.State.Position:F2}s. {Status()}");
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
        double speech = player.State.Position + .2;
        double silence = player.State.Duration - 1;
        ui.Timeline.Value = silence;
        await UntilAsync(() => !player.State.Seeking && Math.Abs(player.State.Position - silence) < .15 &&
            Caption() is not { IsVisible: true, Text.Length: > 0 }, "seek to silence");
        ui.Timeline.Value = speech;
        await UntilAsync(() => !player.State.Seeking && Math.Abs(player.State.Position - speech) < .15 && Matching(),
            "seek back to speech");
        Open();
        Click(InDrawer<Button>("关闭实时字幕"));
        if (ui.Drawer.IsVisible) Click(ui.CloseDrawer);
        await UntilAsync(() => Caption() is not { IsVisible: true, Text.Length: > 0 }, "stop");
        if (!player.State.Paused || !player.State.Muted)
            throw new InvalidOperationException("Caption controls changed mute or pause.");
        Console.WriteLine("PASS  Offline whisper.cpp captions, paused prefetch, visible speech, seek, silence and stop.");
    }
}
