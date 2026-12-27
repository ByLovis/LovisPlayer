using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Services;
using LovisPlayer.Playback;

namespace LovisPlayer.UiTests;

/// <summary>Opt-in pixel test with a fixed local fixture. Ask mpv for its decoded frame
/// with or without test captions. Never capture the desktop or accept a media path.</summary>
internal static class SubtitlePositionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(12);

    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("LovisPlayer-subtitle-");
        try
        {
            string clip = Path.Combine(root.FullName, "fixture.mp4");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Assets", "HDR10.mp4"), clip);
            string first = Path.Combine(root.FullName, "dialogue.srt");
            string second = Path.Combine(root.FullName, "translation.srt");
            string positioned = Path.Combine(root.FullName, "pinned.ass");
            const string cue = "1\n00:00:00,000 --> 00:00:15,950\n";
            await File.WriteAllTextAsync(first, cue + "本地测试字幕。\n\n");
            await File.WriteAllTextAsync(second, cue + "Local test captions.\n\n");
            await File.WriteAllTextAsync(positioned, """
                [Script Info]
                ScriptType: v4.00+
                PlayResX: 1920
                PlayResY: 1080
                [V4+ Styles]
                Format: Name,Fontname,Fontsize,PrimaryColour,SecondaryColour,OutlineColour,BackColour,Bold,Italic,Underline,StrikeOut,ScaleX,ScaleY,Spacing,Angle,BorderStyle,Outline,Shadow,Alignment,MarginL,MarginR,MarginV,Encoding
                Style: Default,Arial,47,&H00FFFFFF,&H0000FF00,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,3,0,2,10,10,10,1
                [Events]
                Format: Layer,Start,End,Style,Name,MarginL,MarginR,MarginV,Effect,Text
                Dialogue: 0,0:00:00.00,0:00:15.00,Default,,0,0,0,,{\pos(960,600)}Fixed test caption
                """);

            using var app = new PlayerServices(root.FullName, new HttpClient(new LibraryHandler()));
            app.Settings.Player = new PlaybackOptions { Mute = true, Volume = 0, Resume = false };
            app.Settings.KeepHistory = app.Settings.ReportProgress = app.Settings.Danmaku.Enabled = false;
            var item = PlayItem.Direct(clip) with { IsTest = true, Subtitles = [first, second, positioned] };
            var player = new PlayerWindow(app, [item], 0)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000,
                Width = 1080,
                Height = 690,
                ShowActivated = false,
                ShowInTaskbar = false
            };
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.Closed += (_, _) => closed.TrySetResult();
            player.Show();
            try { await ExerciseAsync(player, clip, root.FullName); }
            finally
            {
                if (!closed.Task.IsCompleted) player.Close();
                await closed.Task.WaitAsync(Timeout);
            }
            var saved = new SettingsStore(root.FullName).Value.Player;
            Check(saved is { SubtitlePosition: 96, SecondarySubtitlePosition: 29, PlainTextAss: false },
                "Restoring ASS styles changed a subtitle position or did not persist.");
            Console.WriteLine("PASS  Rendered dual subtitles move independently. Pinned ASS can move as plain text and recover its layout.");
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task ExerciseAsync(PlayerWindow player, string clip, string directory)
    {
        var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
        var engine = (MpvPlayer)typeof(PlayerWindow).GetProperty("Engine", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(player)!;
        async Task Wait(Func<bool> condition)
        {
            var timer = Stopwatch.StartNew();
            while (!condition())
            {
                if (timer.Elapsed > Timeout || ui.ErrorButtons.IsVisible || !player.IsVisible)
                    throw new TimeoutException("The subtitle fixture did not reach its expected state.");
                await Task.Delay(25);
            }
        }

        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Slider Position(string name) => ui.DrawerItems.Children.OfType<Slider>().Single(c => AutomationProperties.GetName(c) == name);
        int index = 0;
        async Task<Frame> Capture(bool captions = true)
        {
            await Task.Delay(140);
            Check(player.State.Paused && string.Equals(await engine.GetAsync("path"), clip, StringComparison.OrdinalIgnoreCase),
                "Only the paused synthetic clip may be inspected.");
            string path = Path.Combine(directory, $"frame-{index++}.png");
            await engine.CommandAsync("screenshot-to-file", path, captions ? "subtitles" : "video").WaitAsync(Timeout);
            return await Task.Run(() => Frame.Read(path));
        }

        await Wait(() => ui.Timeline.Value > .1 && player.State.Tracks.Count(t => t.Type == "sub") == 3 &&
            player.State.Tracks.Any(t => t.Selected && t.Title == "dialogue"));
        Click(ui.Toggle);
        await Wait(() => player.State.Paused);
        ui.Timeline.Value = 2.5;
        await Wait(() => !player.State.Seeking && Math.Abs(player.State.Position - 2.5) < .1);
        Click(ui.Subtitle);
        var secondary = ui.DrawerItems.Children.OfType<ComboBox>().Single(c => AutomationProperties.GetName(c) == "第二字幕");
        secondary.SelectedItem = secondary.Items.Cast<string>().Single(label => label.Contains("translation"));
        await Wait(() => player.State.Tracks.Any(t => t.Secondary && t.Title == "translation"));
        await engine.SetAsync("screenshot-format", "png");
        await engine.SetAsync("screenshot-png-compression", "2");
        await Program.CaptureAsync(ui, "subtitle-position");
        var raw = await Capture(captions: false);
        var original = await Capture();
        int middle = raw.Height / 2;
        var bottom = raw.Caption(original, middle);
        var top = raw.Caption(original, 0, middle);
        Position("主字幕位置").Value = 62;
        var raised = await Capture();
        var movedBottom = raw.Caption(raised, middle);
        Check(bottom.Start - movedBottom.Start > raw.Height * .2 && raw.Caption(raised, 0, middle) == top,
            "Moving the primary subtitle failed or moved the secondary subtitle.");
        Position("第二字幕位置").Value = 29;
        var both = await Capture();
        var movedTop = raw.Caption(both, 0, middle);
        Check(movedTop.Start - top.Start > raw.Height * .15 && raw.Caption(both, middle) == movedBottom,
            "Moving the secondary subtitle failed or disturbed the primary subtitle.");
        Console.WriteLine($"  {raw.Width} × {raw.Height} px. Primary {bottom} → {movedBottom}, secondary {top} → {movedTop}.");

        secondary.SelectedIndex = 0;
        await Wait(() => !player.State.Tracks.Any(t => t.Secondary));
        Click(ui.DrawerItems.Children.OfType<Button>().Single(b => AutomationProperties.GetName(b).Contains("pinned")));
        await Wait(() => player.State.Tracks.Any(t => t.Selected && t.Title == "pinned"));
        Click(ui.Subtitle);
        var plain = ui.DrawerItems.Children.OfType<DockPanel>().SelectMany(p => p.Children.OfType<CheckBox>())
            .Single(c => AutomationProperties.GetName(c) == "主字幕纯文本模式");
        Check(plain.IsChecked == false, "Original ASS placement must be preserved by default.");
        var pinned = raw.Caption(await Capture());
        Position("主字幕位置").Value = 34;
        Check(raw.Caption(await Capture()) == pinned, "The fixed ASS position was silently overridden.");
        plain.IsChecked = true;
        var upper = raw.Caption(await Capture());
        Position("主字幕位置").Value = 96;
        var lower = raw.Caption(await Capture());
        Check(upper.Start < pinned.Start && lower.Start > pinned.Start && lower.Start - upper.Start > raw.Height * .4,
            "The plain-text ASS option did not unlock subtitle placement.");
        plain.IsChecked = false;
        Check(raw.Caption(await Capture()) == pinned && Position("第二字幕位置").Value == 29,
            "The fixed ASS position or independent secondary placement was lost.");
        Console.WriteLine($"  ASS pinned {pinned}, plain {upper} → {lower}, restored {pinned}.");
    }

    private sealed record Frame(int Width, int Height, byte[] Pixels)
    {
        internal static Frame Read(string path)
        {
            using var stream = File.OpenRead(path);
            var image = BitmapFrame.Create(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            var converted = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
            byte[] pixels = new byte[converted.PixelWidth * converted.PixelHeight * 4];
            converted.CopyPixels(pixels, converted.PixelWidth * 4, 0);
            return new(converted.PixelWidth, converted.PixelHeight, pixels);
        }

        internal (int Start, int End) Caption(Frame composed, int from = 0, int? to = null)
        {
            Check(Width == composed.Width && Height == composed.Height, "Inconsistent frame sizes.");
            int first = Height, last = -1;
            for (int y = from; y < (to ?? Height); y++)
            {
                // Ignore rounding noise and isolated dots. A caption row changes several pixels.
                int changed = 0;
                for (int x = 0, p = y * Width * 4; x < Width; x++, p += 4)
                {
                    if (Math.Abs(Pixels[p + 1] - composed.Pixels[p + 1]) <= 12 || ++changed < 9) continue;
                    first = Math.Min(first, y);
                    last = y;
                    break;
                }
            }
            Check(last >= first, "No rendered subtitle found.");
            return (first, last);
        }
    }

    private static void Check(bool result, string message)
    {
        if (!result) throw new InvalidOperationException(message);
    }
}
