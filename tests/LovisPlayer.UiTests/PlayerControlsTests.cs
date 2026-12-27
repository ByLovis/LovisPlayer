using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Desktop.Services;
using LovisPlayer.Playback;

namespace LovisPlayer.UiTests;

internal static class PlayerControlsTests
{
    private const string Primary = "独立中文字幕";
    private const string Secondary = "Independent English captions";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(22);

    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("LovisPlayer-controls-");
        try
        {
            string source = Path.Combine(AppContext.BaseDirectory, "Assets", "HDR10.mp4");
            string first = Path.Combine(root.FullName, "第一项.mp4");
            string next = Path.Combine(root.FullName, "第二项.mp4");
            File.Copy(source, first);
            File.Copy(source, next);
            // Deliberately unrelated names exercise sub-add instead of mpv's stem matching.
            string subtitles = Directory.CreateDirectory(Path.Combine(root.FullName, "字幕")).FullName;
            string zh = Path.Combine(subtitles, Primary + ".srt");
            string en = Path.Combine(subtitles, Secondary + ".srt");
            const string cue = "1\n00:00:00,050 --> 00:00:15,950\n";
            await File.WriteAllTextAsync(zh, cue + "本地测试字幕。\n\n");
            await File.WriteAllTextAsync(en, cue + "Local test captions.\n\n");
            // A valid local sidecar is deliberately present. The player must use only the mock service.
            await File.WriteAllTextAsync(Path.ChangeExtension(first, "xml"),
                """<i><d p="0,5,25,16777215,100,0,1,1">不得显示本地弹幕</d></i>""");

            var danmu = new DanmuPlayerFixture();
            using var app = new PlayerServices(root.FullName, new HttpClient(new LibraryHandler()), new HttpClient(danmu));
            await DanmuPlayerFixture.CheckQueriesAsync(app, first);
            app.Settings.Player = new PlaybackOptions
            {
                Mute = true,
                AutoNext = false,
                Subtitles = true,
                Skip = SkipMode.Prompt,
                IntroSeconds = 6
            };
            app.Settings.Danmaku.Enabled = false;
            app.Settings.Danmaku.ApiAddress = DanmuPlayerFixture.Address;
            app.Settings.Danmaku.AllowFileNames = true;
            app.Settings.ReportProgress = app.Settings.KeepHistory = false;
            var queue = new[]
            {
                PlayItem.Direct(first) with { Subtitles = [zh, en] },
                PlayItem.Direct(next) with { Subtitles = [en, zh] }
            };
            var player = new PlayerWindow(app, queue, 0)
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
            try
            {
                await ExerciseAsync(player, queue[1].Title, danmu);
                await AdditionalAsync(player, first, zh, en);
            }
            finally
            {
                if (!closed.Task.IsCompleted) player.Close();
                await closed.Task.WaitAsync(Timeout);
            }
            var saved = new SettingsStore(root.FullName).Value;
            Check(saved.Player is { SubtitlePosition: 62, SecondarySubtitlePosition: 29, PlainTextAss: false },
                "Subtitle positions did not survive a profile reload.");
            var restored = saved.Danmaku;
            Check(restored is { ApiAddress: DanmuPlayerFixture.Address, AllowFileNames: true, Position: .5, BlockedWords: "离线屏蔽词" },
                "Masked service, consent, vertical position or filters did not survive a profile reload.");
            Console.WriteLine("PASS  Keyboard pause, intro skip, aspect ratio, dual subtitle positions, danmaku toggles and track reset.");
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task ExerciseAsync(PlayerWindow player, string nextTitle, DanmuPlayerFixture danmu)
    {
        var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
        // Only observe the native player. All state changes go through actual routed UI events.
        var engine = typeof(PlayerWindow).GetProperty("Engine", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(player) as MpvPlayer ?? throw new InvalidOperationException("Missing player diagnostics.");

        async Task UntilAsync(Func<bool> ready, string failure)
        {
            var timer = Stopwatch.StartNew();
            while (!ready())
            {
                if (!player.IsVisible || ui.ErrorButtons.IsVisible || timer.Elapsed >= Timeout)
                    throw new InvalidOperationException($"{failure} {ui.NameLabel.Text} {ui.StatusText.Text}");
                await Task.Delay(30);
            }
        }

        bool Tracks(string primary, string? secondary = null)
        {
            var tracks = engine.Snapshot.Tracks.Where(t => t.Type == "sub").ToArray();
            return tracks.Length == 2 && tracks.All(t => t.External) &&
                tracks.SingleOrDefault(t => t.Selected && !t.Secondary)?.Title == primary &&
                tracks.SingleOrDefault(t => t.Secondary)?.Title == secondary;
        }

        ComboBox Open(Button button, string label)
        {
            if (ui.Drawer.IsVisible) Click(ui.CloseDrawer);
            Click(button);
            return ui.DrawerItems.Children.OfType<ComboBox>()
                .Single(c => AutomationProperties.GetName(c) == label);
        }

        ComboBox Captions() => Open(ui.Subtitle, "第二字幕");
        ComboBox Aspect() => Open(ui.OptionsButton, "画面比例");
        CheckBox Toggle(string name) => ui.DrawerItems.Children.OfType<DockPanel>()
            .SelectMany(panel => panel.Children.OfType<CheckBox>()).Single(c => AutomationProperties.GetName(c) == name);

        await UntilAsync(() => ui.Timeline.Value > .1 && ui.AcceptSkip.IsVisible, "Missing intro prompt.");
        Press(ui, Key.Space);
        await UntilAsync(() => engine.Snapshot.Paused && Equals(ui.Toggle.Content, Glyph.PlaySolid), "Space did not pause.");
        await UntilAsync(() => Tracks(Primary), "The two explicit subtitles were not loaded or the first was not selected.");
        Check(ui.Toggle.Focusable && KeyboardNavigation.GetIsTabStop(ui.Toggle) && ui.Toggle.FocusVisualStyle != null &&
            !KeyboardNavigation.GetIsTabStop(ui.Surface), "Keyboard cues or button navigation were disabled.");
        ui.TopBar.Visibility = ui.Bottom.Visibility = Visibility.Collapsed;
        Press(ui, Key.Tab, expected: false);
        Check(ui.TopBar.IsVisible && ui.Bottom.IsVisible, "Tab did not reveal the player controls.");
        Press(ui.Sound, Key.Space, expected: false);
        Press(ui.GoBack, Key.Enter, expected: false);
        Press(ui, Key.P, expected: false);
        Check(ui.FindName("Mini") == null && !PlayerLabels.Shortcuts.Any(s => s.Action.Contains("小窗")),
            "The removed picture-in-picture mode is still exposed.");
        Press(ui, Key.Enter);
        await UntilAsync(() => !ui.Skip.IsVisible && ui.Timeline.Value is >= 5.8 and <= 6.2 &&
            !engine.Snapshot.Seeking, "Enter did not skip the opening.");
        Check(engine.Snapshot.Paused, "Skipping the intro resumed a paused movie.");
        var peer = UIElementAutomationPeer.CreatePeerForElement(ui.Timeline);
        if (peer?.GetPattern(PatternInterface.RangeValue) is not IRangeValueProvider position)
            throw new InvalidOperationException("Timeline has no accessible range.");
        position.SetValue(7);
        await UntilAsync(() => engine.Snapshot.Position is >= 6.9 and <= 7.1 && !engine.Snapshot.Seeking &&
            ui.Position.Text.StartsWith("00:07", StringComparison.Ordinal), "Accessible timeline did not seek the decoder.");
        Check(engine.Snapshot.Paused, "An accessible seek resumed a paused movie.");
        Press(ui, Key.Home);
        await UntilAsync(() => ui.Timeline.Value < .2 && !engine.Snapshot.Seeking, "Home did not return to the beginning.");
        Check(!ui.Skip.IsVisible, "A manually revisited intro prompted a second time.");

        void CheckCommentIcon(bool enabled)
        {
            var foreground = enabled ? Ui.ColorOf("BrandAccent") : ui.Audio.Foreground;
            Check(ui.Comments.Foreground == foreground && ui.Comments.Background is SolidColorBrush { Color.A: 0 } &&
                AutomationProperties.GetItemStatus(ui.Comments) == (enabled ? "已开启" : "已关闭"),
                "The comment icon, transparent background and accessible status must follow the switch immediately.");
        }

        CheckCommentIcon(false);
        Click(ui.Comments);
        Check(Toggle("显示弹幕").IsChecked == false, "Danmaku should initially be off.");
        Press(ui, Key.D);
        CheckCommentIcon(true);
        await UntilAsync(() => ui.Danmaku.Count == 1 && VisualTreeHelper.GetChildrenCount(ui.Danmaku) == 1,
            "D did not load and display the API comment at the paused position.");
        Check(Toggle("显示弹幕").IsChecked == true, "The open drawer did not reflect the D shortcut.");
        CheckCommentIcon(true);
        await danmu.ExerciseAsync(ui, Toggle("显示弹幕"), UntilAsync);
        Press(ui, Key.D);
        CheckCommentIcon(false);
        Check(Toggle("显示弹幕").IsChecked == false && VisualTreeHelper.GetChildrenCount(ui.Danmaku) == 0,
            "D left the previous comment visible or its switch enabled.");
        await danmu.RequestBeforeSwitchAsync(ui);

        var ratio = Aspect();
        Check(ratio.SelectedIndex == 0, "The initial video aspect was overridden.");
        ratio.SelectedItem = "4 : 3";
        var applied = await engine.GetAsync("video-aspect-override").WaitAsync(Timeout);
        Check(double.TryParse(applied, CultureInfo.InvariantCulture, out double value) && Math.Abs(value - 4d / 3d) < .0001,
            "The selected aspect was not applied to the decoder.");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(Equals(Aspect().SelectedItem, "4 : 3"), "Reopening video settings lost the aspect ratio.");

        var captions = Captions();
        Check(captions.Items.Count == 2 && captions.SelectedIndex == 0 &&
            captions.Items[1].ToString()!.Contains(Secondary, StringComparison.Ordinal),
            "The secondary selector must offer only Off and the other track.");
        captions.SelectedIndex = 1;
        await UntilAsync(() => Tracks(Primary, Secondary), "The secondary track was not activated.");
        Check(Equals(Captions().SelectedItem, captions.Items[1]), "The secondary selection was lost on reopening.");
        await PlacementAsync(player, ui, engine);
        Captions();
        await CheckPlacementAsync(ui, engine, 62, 29);
        foreach (var visibility in new[] { "no", "yes" })
        {
            Press(ui, Key.S);
            Check(Toggle("显示字幕").IsChecked == (visibility == "yes") &&
                await engine.GetAsync("sub-visibility").WaitAsync(Timeout) == visibility &&
                await engine.GetAsync("secondary-sub-visibility").WaitAsync(Timeout) == visibility &&
                Tracks(Primary, Secondary), "S must update the drawer and both subtitles without losing track selection.");
        }

        Captions().SelectedIndex = 0;
        await UntilAsync(() => Tracks(Primary), "Disabling the second track also affected the primary selection.");
        Check(Captions().SelectedIndex == 0 && await engine.GetAsync("secondary-sid").WaitAsync(Timeout) == "no",
            "The second subtitle remained active after choosing Off.");
        // Switching on while hidden must reveal both tracks. An immediately following Off
        // selection must win even if the previous visibility commands are still in flight.
        var rapid = Captions();
        Press(ui, Key.S);
        rapid.SelectedIndex = 1;
        rapid.SelectedIndex = 0;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(Toggle("显示字幕").IsChecked == true && await engine.GetAsync("secondary-sid").WaitAsync(Timeout) == "no",
            "A late secondary track command overrode the last selection.");
        await UntilAsync(() => Tracks(Primary), "Rapid selection left an unexpected secondary track.");
        Captions().SelectedIndex = 1;
        await UntilAsync(() => Tracks(Primary, Secondary), "Cannot re-enable the secondary subtitle.");
        var delay = ui.DrawerItems.Children.OfType<Slider>().Single(s => AutomationProperties.GetName(s) == "字幕延迟");
        delay.Value = 1.5;
        Check(await engine.GetAsync("sub-delay").WaitAsync(Timeout) is { } offset &&
            double.Parse(offset, CultureInfo.InvariantCulture) == 1.5, "Subtitle delay did not reach the decoder.");

        long previous = engine.Snapshot.LoadId;
        Click(ui.CloseDrawer);
        Press(ui, Key.PageDown);
        await UntilAsync(() => ui.NameLabel.Text == nextTitle && engine.Snapshot.LoadId != previous &&
            ui.Timeline.Value > .1 && Tracks(Secondary), "The next queue item inherited the previous subtitle selection.");
        await danmu.VerifySwitchAsync();
        Check(ui.Danmaku.Count == 0, "The next queue item inherited the previous comments.");
        var second = Captions();
        Check(second.SelectedIndex == 0 && second.Items.Count == 2 &&
            second.Items[1].ToString()!.Contains(Primary, StringComparison.Ordinal),
            "The new item retained the old secondary track or duplicated a subtitle.");
        Check(await engine.GetAsync("sub-delay").WaitAsync(Timeout) is { } reset &&
            double.Parse(reset, CultureInfo.InvariantCulture) == 0, "The previous item's subtitle delay leaked.");
        await CheckPlacementAsync(ui, engine, 62, 29);
    }

    private static TransportSlider Placement(PlayerOverlay ui, string name) =>
        ui.DrawerItems.Children.OfType<TransportSlider>().Single(s => AutomationProperties.GetName(s) == name);

    private static async Task CheckPlacementAsync(PlayerOverlay ui, MpvPlayer engine, int primary, int secondary)
    {
        async Task CheckLane(string label, string property, int expected)
        {
            string? value = await engine.GetAsync(property).WaitAsync(Timeout);
            Check(Placement(ui, label).Value == expected &&
                double.TryParse(value, CultureInfo.InvariantCulture, out double actual) && actual == expected,
                $"{label} expected {expected}, engine reported {value}.");
        }

        await CheckLane("主字幕位置", "sub-pos", primary);
        await CheckLane("第二字幕位置", "secondary-sub-pos", secondary);
    }

    private static async Task PlacementAsync(PlayerWindow player, PlayerOverlay ui, MpvPlayer engine)
    {
        ui.UpdateLayout();
        await CheckPlacementAsync(ui, engine, 96, 0);
        var first = Placement(ui, "主字幕位置");
        var second = Placement(ui, "第二字幕位置");
        Check(first is { Minimum: 0, Maximum: 100 } && second is { Minimum: 0, Maximum: 100 },
            "The subtitle position range must include the top and bottom.");
        if (Keyboard.Modifiers == ModifierKeys.None)
        {
            Press(first, Key.Up, expected: false);
            Press(first, Key.Left, expected: false);
            Press(first, Key.Home, expected: false);
        }
        first.BeginGesture(6);
        first.MoveTo(6 + (first.ActualWidth - 12) * .42);
        first.EndGesture(6 + (first.ActualWidth - 12) * .62);
        await CheckPlacementAsync(ui, engine, 62, 0);
        second.Value = 29;
        await CheckPlacementAsync(ui, engine, 62, 29);

        const ModifierKeys alternate = ModifierKeys.Control | ModifierKeys.Shift;
        Check(!player.NudgeSubtitle(Key.Up, ModifierKeys.None) &&
            !player.NudgeSubtitle(Key.Left, ModifierKeys.Control) &&
            player.NudgeSubtitle(Key.Up, ModifierKeys.Control) &&
            player.NudgeSubtitle(Key.Down, alternate), "Subtitle shortcuts intercepted volume or seek.");
        await CheckPlacementAsync(ui, engine, 61, 30);
        var reset = ui.DrawerItems.Children.OfType<DockPanel>().SelectMany(p => p.Children.OfType<Button>())
            .Single(b => AutomationProperties.GetName(b) == "恢复字幕位置");
        Click(reset);
        player.NudgeSubtitle(Key.Up, alternate);
        await CheckPlacementAsync(ui, engine, 96, 0);
        first.Value = 62;
        second.Value = 29;
        await CheckPlacementAsync(ui, engine, 62, 29);
        Check(engine.Snapshot.Paused, "Adjusting subtitles resumed playback.");
    }

    private static async Task AdditionalAsync(PlayerWindow player, string first, string zh, string en)
    {
        var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
        var clock = Stopwatch.StartNew();
        async Task UntilAsync(Func<bool> ready, string failure)
        {
            while (!ready())
            {
                if (clock.Elapsed >= Timeout || ui.ErrorButtons.IsVisible) throw new InvalidOperationException(failure);
                await Task.Delay(30);
            }
        }

        var relative = Path.GetRelativePath(Environment.CurrentDirectory, first);
        var forwarded = OpenRequest.CommandLine([relative, zh]);
        Check(forwarded.SequenceEqual([first, zh]), "The forwarding process did not resolve relative paths.");
        const string link = "https://example.invalid/a.m3u8?expires=123";
        var remote = await OpenRequest.ParseAsync(OpenRequest.CommandLine([link]), default);
        Check(remote.Items.Single().Path == link, "A signed direct stream should not become a file or a playlist.");
        var folder = Path.GetDirectoryName(first)!;
        Check((await OpenRequest.ParseAsync([folder], default)).Folder == folder, "Directory misclassified.");
        var playlist = Path.ChangeExtension(first, "m3u8");
        Check((await OpenRequest.ParseAsync([playlist], default)).Playlist == playlist, "Local subscription misclassified.");
        foreach (string invalid in new[] { "https://user:password@example.invalid/movie", "--version", "a\nb.mp4" })
        {
            try { OpenRequest.CommandLine([invalid]); throw new InvalidOperationException("Invalid argument passed."); }
            catch (ArgumentException) { }
        }

        // Forward while a real player is active. A video switches the queue, then subtitle-only
        // launches attach to the new item without opening a new player. XML/JSON are ignored in mixed queues.
        var mixed = await OpenRequest.ParseAsync(OpenRequest.CommandLine([first, zh, Path.ChangeExtension(first, "xml"),
            Path.ChangeExtension(first, "JSON")]), default);
        Check(mixed.Items.Single().Path == first && mixed.Items[0].Subtitles.SequenceEqual([zh]),
            "A metadata file became a video or prevented a subtitle from attaching.");
        foreach (string extension in new[] { "xml", "JSON", "danmaku.xml", "danmu.json" })
        {
            var files = OpenRequest.CommandLine([Path.ChangeExtension(first, extension)]);
            try { await OpenRequest.ParseAsync(files, default); throw new InvalidOperationException("Metadata became media."); }
            catch (ArgumentException) { }
        }

        player.OpenAdditional(forwarded);
        await UntilAsync(() => ui.NameLabel.Text == Path.GetFileName(first) && ui.Timeline.Value > .12 && !ui.Status.IsVisible,
            "Another launch did not replace the playing item.");
        await UntilAsync(() => !ui.Drawer.IsVisible && ui.Previous.IsEnabled && !ui.Next.IsEnabled,
            "Newly opened video was not appended after the current item.");
        player.OpenAdditional([en]);
        await UntilAsync(() => ui.Message.IsVisible && ui.MessageLabel.Text.Contains(Secondary, StringComparison.Ordinal),
            "Another launch did not attach its subtitle.");
        player.OpenAdditional([Path.ChangeExtension(first, "xml")]);
        await UntilAsync(() => ui.Message.IsVisible && ui.MessageLabel.Text.Contains("XML", StringComparison.Ordinal),
            "A local XML file did not produce a clear message.");
        Check(ui.Danmaku.Count == 0, "Another launch loaded a local comment file.");
        Check(ui.NameLabel.Text == Path.GetFileName(first), "An attachment-only launch changed the movie.");
        Press(ui, Key.Space);
        await UntilAsync(() => Equals(ui.Toggle.Content, Glyph.PlaySolid), "Queue setup could not pause playback.");
        Press(ui, Key.Q);
        await UntilAsync(() => ui.Drawer.IsVisible && ui.DrawerTitle.Text == "播放队列", "Queue did not open.");
        double before = ui.Timeline.Value;
        var engine = (MpvPlayer)typeof(PlayerWindow).GetProperty("Engine", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(player)!;
        long originalLoad = engine.Snapshot.LoadId;
        int? subtitle = engine.Snapshot.Tracks.FirstOrDefault(t => t.Type == "sub" && t.Selected)?.Id;
        player.OpenAdditional([first, link], append: true);
        await UntilAsync(() => ui.Next.IsEnabled && ui.DrawerItems.Children.OfType<Button>().Count() == 5,
            "Appending to a paused queue did not refresh its rows or navigation.");
        await Task.Delay(300);
        Check(engine.Snapshot.LoadId == originalLoad && engine.Snapshot.Paused && Math.Abs(ui.Timeline.Value - before) < .1 &&
              engine.Snapshot.Tracks.FirstOrDefault(t => t.Type == "sub" && t.Selected)?.Id == subtitle &&
              ui.Danmaku.Count == 0 && ui.NameLabel.Text == Path.GetFileName(first),
            "Appending a file and link disturbed the active session.");
        Check(ui.DrawerItems.Children.OfType<Button>().All(b =>
            !AutomationProperties.GetName(b).Contains("expires", StringComparison.Ordinal)), "Link query surfaced in queue.");
        Click(ui.DrawerItems.Children.OfType<Button>().ElementAt(2));
        Check(!ui.Drawer.IsVisible && engine.Snapshot.LoadId == originalLoad, "Selecting the current item restarted playback.");
        Console.WriteLine("PASS  Appending local and signed media preserves queue index, pause, position and subtitle selection.");
        player.OpenAdditional([Path.Combine(folder, "missing-fixture.mp4")]);
        await UntilAsync(() => ui.ErrorButtons.IsVisible, "A missing file did not expose recovery actions.");
        player.OpenAdditional([first]);
        while (ui.ErrorButtons.IsVisible && clock.Elapsed < Timeout) await Task.Delay(25);
        await UntilAsync(() => !ui.ErrorButtons.IsVisible && !ui.Status.IsVisible &&
            ui.NameLabel.Text == Path.GetFileName(first) && ui.Timeline.Value > .1,
            "An earlier failed load blocked a new open request.");
        Console.WriteLine("PASS  An independent launch recovers from a missing file without restarting the application.");
        Console.WriteLine("PASS  Relative arguments, signed links, folder and playlist routing, active player switching and attachments.");
    }

    private static void Press(UIElement target, Key key, bool expected = true)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target), Environment.TickCount, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        };
        target.RaiseEvent(args);
        Check(args.Handled == expected, $"Unexpected shortcut handling for {key}.");
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
    }
}
