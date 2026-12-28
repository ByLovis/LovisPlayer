using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Services;
using LovisPlayer.Playback;

namespace LovisPlayer.UiTests;

internal static class TrackPickerTests
{
    internal static async Task RunAsync(string? fixtureDirectory = null)
    {
        CheckScope();
        string? input = fixtureDirectory == null ? null : Path.Combine(fixtureDirectory, "tracks.mkv");
        var root = Directory.CreateTempSubdirectory("LovisPlayer-tracks-");
        try
        {
            var library = new LibraryHandler();
            library.UseTitleArt();
            var fixture = new Fixture(library, input == null ? [] : await File.ReadAllBytesAsync(input));
            using var app = new PlayerServices(root.FullName, new HttpClient(fixture),
                translationHttp: new HttpClient(fixture, disposeHandler: false));
            await using var relay = new MediaRelay(app.Http);
            fixture.Video = relay.Register(new WebMedia(new Uri("http://127.0.0.1/movie.mkv")));
            fixture.Captions = relay.Register(new WebMedia(new Uri("http://127.0.0.1/external.srt")), subtitle: true);
            fixture.Audio = relay.Register(new WebMedia(new Uri("http://127.0.0.1/external.wav")));
            var server = new LibrarySource
            {
                Kind = SourceKind.Emby,
                ServerId = "test",
                UserId = "fixture",
                Secret = "offline",
                Name = "集成测试",
                Address = new Uri(new Uri(fixture.Video), "/emby/").AbsoluteUri
            };
            app.Settings.Sources.Add(server);
            app.Select(server);
            app.Settings.Player.Mute = true;
            app.Settings.Player.Subtitles = false;
            app.Settings.Player.AudioLanguages = "eng";
            app.Settings.Player.AutoNext = false;
            app.Settings.KeepHistory = app.Settings.Danmaku.Enabled = false;
            var shell = new MainWindow(app)
            {
                Left = -20000,
                Top = -20000,
                Width = 1290,
                Height = 838,
                ShowActivated = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                ShowInTaskbar = false
            };
            try
            {
                shell.Show();
                Button? Action(string name) => Named<Button>(shell.Page, name);
                ComboBox Picker(string name) => Named<ComboBox>(shell.Page, "播放" + name)
                    ?? throw new InvalidOperationException("Missing picker " + name);
                await UntilAsync(() => Action("查看详情") is { IsLoaded: true, IsVisible: true, IsEnabled: true } &&
                    shell.Busy.Visibility == Visibility.Collapsed, "No mounted home detail button.");
                var home = shell.Page;
                Click(Action("查看详情")!);
                Check(shell.Page != home, "The carousel was not mounted when its action was invoked.");
                await UntilAsync(() => shell.Page.IsLoaded && shell.Busy.Visibility == Visibility.Collapsed,
                    "Movie detail request did not complete.");
                shell.UpdateLayout();
                Check(Action("立即播放") != null, "The mocked movie detail has no play action.");
                Check(Picker("版本").Items.Count == 2 && Picker("音频").Items.Count == 3 &&
                    Picker("字幕").Items.Count == 5, "Incorrect automatic, off, internal or external choices.");
                var labels = Picker("版本").Items.Cast<string>().ToArray();
                Check(labels[0].StartsWith(Format.Join("1080P", "18 Mbps", "SDR"), StringComparison.Ordinal) &&
                    labels[0].Contains("原始版本") && labels[0].Contains("4 GB") &&
                    labels[1].StartsWith(Format.Join("4K", "25 Mbps", "Dolby Vision"), StringComparison.Ordinal) &&
                    labels[1].Contains("剧场版"), "The menu lost quality or file identity.");
                Picker("音频").SelectedIndex = 2;
                Picker("字幕").SelectedIndex = 4;
                Check(shell.Page.PlaybackSelection is { VersionId: "original", Streams: { AudioIndex: 2, SubtitleIndex: 9 } },
                    "A manual track did not bind its source.");
                Check(app.Settings.VersionChoices.Count == 0, "Changing tracks stored an automatic file choice.");
                Check(Picker("字幕").Text.Contains("外挂") && Picker("音频").Text.Contains("中文"),
                    "The selected language or external marker is missing.");
                foreach (double width in new[] { 1290d, 852d })
                {
                    shell.Width = width;
                    shell.Height = width == 852 ? 612 : 838;
                    await UntilAsync(() => Math.Abs(shell.ActualWidth - width) < 2, "Resize timed out.");
                    shell.UpdateLayout();
                    var boxes = new[] { Picker("版本"), Picker("音频"), Picker("字幕") };
                    CheckVersionChoice(boxes[0], "1080P", "18", "SDR");
                    double top = boxes[0].TranslatePoint(default, shell).Y;
                    Check(boxes.All(box => box.IsVisible && box.ActualWidth > 82 &&
                        Math.Abs(box.TranslatePoint(default, shell).Y - top) < 1.5 &&
                        box.TranslatePoint(new Point(box.ActualWidth, 0), shell).X <= shell.ActualWidth),
                        "A picker collapsed, wrapped or escaped the window.");
                    Check(boxes.All(box => Program.Descendants<TextBlock>(box)
                            .Any(label => label.Text == AutomationProperties.GetItemStatus(box))) &&
                          AutomationProperties.GetItemStatus(boxes[2]).Contains("外挂") &&
                          AutomationProperties.GetItemStatus(boxes[1]).Contains("中文"),
                        "The collapsed label lost the language or sidecar marker.");
                    await Program.CaptureAsync(shell, width == 852 ? "track-picker-compact" : "track-picker");
                }
                await CheckDuplicateVersionsAsync(shell);
                await shell.RefreshAfterPlaybackAsync();
                Check(Picker("字幕").SelectedIndex == 4 && Picker("音频").SelectedIndex == 2,
                    "Refreshing progress forgot the selected tracks.");
                Picker("版本").SelectedIndex = 1;
                shell.UpdateLayout();
                CheckVersionChoice(Picker("版本"), "4K", "25", "Dolby Vision", "DV");
                var restored = new SettingsStore(root.FullName).Value;
                var movie = fixture.Movie;
                var detail = new DetailPlayback(movie, (_, _, _, _) => { });
                var reopened = new DetailPickers(new MainWindow.PageContent(), detail, restored, () => { }, server,
                    () => throw new InvalidOperationException("Restoring a choice wrote it back."));
                reopened.SetTarget(movie, null, default);
                Check(Named<ComboBox>(reopened, "播放版本")?.SelectedIndex == 1 &&
                    detail.SourceFor(movie)?.Id == "alternate" && detail.Selection == new DetailSelection(movie.Id, null, false, default),
                    "A fresh detail page did not restore the saved version as an unpinned default.");
                Check(Picker("音频").SelectedIndex == 0 && Picker("音频").Items.Count == 2 &&
                    Picker("字幕").SelectedIndex == 0 && Picker("字幕").Items.Count == 2,
                    "The alternate version inherited unrelated tracks.");
                Picker("字幕").SelectedIndex = 1;
                Check(shell.Page.PlaybackSelection.Streams == new StreamSelection(null, -1), "Off and automatic conflated.");
                Picker("版本").SelectedIndex = 0;
                Picker("音频").SelectedIndex = 2;
                Picker("字幕").SelectedIndex = 4;
                if (input != null) await CheckPlaybackAsync(shell, fixture, app);
                else await CheckReportsAsync(app, server, fixture);
                await CheckSeriesAsync(shell, fixture, app, input != null);
                Console.WriteLine("PASS  Edition-specific audio and subtitles, navigation, compact sizing and Emby reports.");
            }
            finally { shell.Close(); }
            if (input != null) await CheckEngineAsync(input);
        }
        finally { root.Delete(recursive: true); }
    }

    private static void CheckVersionChoice(ComboBox box, string resolution, string rate, params string[] ranges)
    {
        var status = AutomationProperties.GetItemStatus(box);
        var text = Program.Descendants<TextBlock>(box).Single(t => t.Text == status);
        var probe = new TextBlock { FontFamily = text.FontFamily, FontSize = text.FontSize, Text = status };
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Check(status.Contains(resolution) && status.Contains(rate) && ranges.Any(range => status.Contains(range)) &&
            probe.DesiredSize.Width <= text.ActualWidth + 1 && AutomationProperties.GetHelpText(box) == box.Text,
            $"The selected version clipped or lost its quality at {box.ActualWidth:F0} DIP: {status}.");
    }

    private static async Task CheckDuplicateVersionsAsync(MainWindow shell)
    {
        // Eight seconds makes each file's byte count equal to its estimated bit/s.
        var item = new MediaItem
        {
            Id = "twins",
            Type = "Movie",
            RunTimeTicks = TimeSpan.FromSeconds(8).Ticks,
            MediaSources = Enumerable.Range(1, 12).Select(i => new MediaSource
            {
                Id = $"file-{i}",
                Size = i switch { <= 2 => 23_450_000, <= 4 => 500_000, _ => 123_450_000 },
                MediaStreams =
                [
                    new() { Type = "Video", Width = 1920, ExtendedVideoType = "HDR10Plus" },
                    new() { Type = "Audio", Index = 1, Language = "eng" },
                    new() { Type = "Subtitle", Index = 2, Language = "chi" }
                ]
            }).ToArray()
        };
        var playback = new DetailPlayback(item, (_, _, _, _) => { });
        var row = new DetailPickers(new MainWindow.PageContent(), playback, new PlayerSettings(), () => { },
            new LibrarySource(), () => { }) { Width = 412 };
        row.SetTarget(item, null, CancellationToken.None);
        shell.Page.Children.Add(row);
        try
        {
            var box = Named<ComboBox>(row, "播放版本")!;
            await UntilAsync(() => box.IsLoaded, "Duplicate version picker not loaded.");
            shell.UpdateLayout();
            double width = box.ActualWidth;
            foreach (int file in new[] { 1, 2, 3, 4, 11, 12 })
            {
                box.SelectedIndex = file - 1;
                shell.UpdateLayout();
                string rate = file switch { <= 2 => $"{23.45:0.##}", <= 4 => "500", _ => $"{123.45:0.##}" };
                CheckVersionChoice(box, "1080P", rate, "HDR10+");
                string text = AutomationProperties.GetItemStatus(box);
                Check(text.EndsWith($"#{file}", StringComparison.Ordinal) &&
                    text.Contains(file is 3 or 4 ? "k" : "M") && box.FontSize is >= 11.5 and <= 13 &&
                    Math.Abs(box.ActualWidth - width) < 1 && Named<ComboBox>(row, "播放音频")!.ActualWidth > 90 &&
                    Named<ComboBox>(row, "播放字幕")!.ActualWidth > 90,
                    $"Version identity, bitrate unit or track space lost at 412 DIP: {text}.");
            }
            row.Width = 608;
            shell.UpdateLayout();
            Check(box.FontSize == 13, "The compact font persisted after expansion.");
        }
        finally { shell.Page.Children.Remove(row); }
        Console.WriteLine("PASS  Compact HDR10+ editions retain duplicate numbers and sub-megabit rates.");
    }

    private static void CheckScope()
    {
        var owner = new MediaItem { Type = "Series", Id = "series" };
        var first = new MediaItem { Type = "Episode", Id = "one" };
        var copy = new MediaItem { Type = "Episode", Id = "one" };
        var second = new MediaItem { Type = "Episode", Id = "two" };
        MediaItem[] queue = [copy, second];
        var calls = new List<(string? Version, StreamSelection Streams)>();
        var playback = new DetailPlayback(owner, (_, _, version, _, streams) => calls.Add((version, streams)));
        playback.SetTarget(first);
        playback.Select(new MediaSource { Id = "file" }, false, new(5, 7));
        playback.Start(copy, queue);
        playback.Start(first, queue, true);
        playback.Start(second, queue);
        playback.SetTarget(second);
        playback.Start(second, queue);
        Check(calls.SequenceEqual([("file", new(5, 7)), ("file", new(5, 7)), (null, default), (null, default)]),
            "Episode details, quick play and restart did not respect source ownership.");
        MediaTrack[] twins = [new() { Type = "Audio", Index = 7, Language = "eng" },
            new() { Type = "Audio", Index = 12, Language = "eng" }];
        Check(!MediaFileFacts.TrackSummaries(twins, 0).Intersect(MediaFileFacts.TrackSummaries(twins, 1)).Any(),
            "Two tracks with the same language lost their identity.");
        MediaSource Copy(string id) => new()
        {
            Id = id,
            Name = "正片",
            Bitrate = 12_000_000,
            MediaStreams = [new() { Type = "Video", Width = 3840, ExtendedVideoType = "HDR10" }]
        };
        MediaSource[] files = [Copy("A"), Copy("B"), new() { Id = "C" }, new() { Id = "D" }];
        var choices = DetailPickers.VersionLabels(new() { MediaSources = files }, files);
        Check(choices.Select(c => c.Label).Distinct().Count() == files.Length &&
            !choices[0].Summaries.Intersect(choices[1].Summaries).Any() &&
            !choices[2].Summaries.Intersect(choices[3].Summaries).Any() &&
            choices[0].Summaries.All(label => label.Contains("4K") && label.Contains("12") && label.Contains("HDR10")) &&
            choices[2].Summaries.All(label => label.Contains("画质未知")), "Identical or unknown versions are ambiguous.");
    }

    private static async Task CheckSeriesAsync(MainWindow shell, Fixture fixture, PlayerServices app, bool play)
    {
        app.Settings.SubtitleTranslation = new() { Endpoint = "https://translation.invalid/v1", ApiKey = "fixture-key" };
        Click(shell.BackButton);
        Button[] Galleries() => Program.Descendants<Button>(shell.Page)
            .Where(b => AutomationProperties.GetName(b) == "查看全部").ToArray();
        await UntilAsync(() => shell.Page.IsLoaded && shell.Busy.Visibility == Visibility.Collapsed && Galleries().Length > 1,
            "Could not return to home.");
        Click(Galleries()[^1]);
        await UntilAsync(() => Named<Button>(shell.Page, "星环观测站") is { IsLoaded: true }, "Series gallery unavailable.");
        Click(Named<Button>(shell.Page, "星环观测站")!);
        await UntilAsync(() => shell.Page.PlaybackSelection.TargetId == "Episode-1" &&
            Named<ComboBox>(shell.Page, "播放音频") is { IsLoaded: true }, "The series did not fetch the play target's streams.");
        var audio = Named<ComboBox>(shell.Page, "播放音频")!;
        var sub = Named<ComboBox>(shell.Page, "播放字幕")!;
        Check(sub.Items.Count == 8 && sub.Items[5].ToString()!.StartsWith("AI 翻译") && fixture.Translations == 0,
            "Missing opt-in choices or selection translated during browsing.");
        sub.SelectedIndex = 5;
        Check(shell.Page.PlaybackSelection is
        {
            TargetId: "Episode-1", VersionId: "episode",
            Streams: { TranslateSubtitle: true, SubtitleIndex: 3 }
        }, "AI choice lost its source stream.");
        await Program.CaptureAsync(shell, "track-picker-translation");
        if (play)
        {
            await CheckTranslationPlaybackAsync(shell, fixture, 3);
            await UntilAsync(() => Named<ComboBox>(shell.Page, "播放字幕") is { IsLoaded: true } && !shell.Busy.IsVisible,
                "Series did not return from translated playback.");
            sub = Named<ComboBox>(shell.Page, "播放字幕")!;
            sub.SelectedIndex = 7;
            await CheckTranslationPlaybackAsync(shell, fixture, 9);
            await UntilAsync(() => Named<ComboBox>(shell.Page, "播放字幕") is { IsLoaded: true } && !shell.Busy.IsVisible,
                "Series did not return from translated external track.");
            sub = Named<ComboBox>(shell.Page, "播放字幕")!;
            audio = Named<ComboBox>(shell.Page, "播放音频")!;
        }
        audio.SelectedIndex = 3;
        sub.SelectedIndex = 1;
        Check(shell.Page.PlaybackSelection is { TargetId: "Episode-1", VersionId: "episode", Streams: { AudioIndex: 7, SubtitleIndex: -1, TranslateSubtitle: false } }
            && audio.Text.Contains("外挂") && sub.Text == "关闭", "The series lost its scoped audio or off setting.");
        await Program.CaptureAsync(shell, "track-picker-episode");
        if (!play) return;
        app.Settings.Player.Subtitles = true;
        fixture.Reports.Clear();
        Click(Named<Button>(shell.Page, "播放 S01E01")!);
        await UntilAsync(() => Application.Current.Windows.OfType<PlayerWindow>().Any(), "Series player did not open.");
        var player = Application.Current.Windows.OfType<PlayerWindow>().Single();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.Closed += (_, _) => closed.TrySetResult();
        try
        {
            await UntilAsync(() => player.State.Tracks.Any(t => t is { Type: "audio", Selected: true, External: true })
                && fixture.Reports.Contains(new(7, -1)), "External audio or preselected subtitle off did not reach Emby.");
            var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
            Click(ui.Subtitle);
            Check(Named<CheckBox>(ui.DrawerItems, "显示字幕")?.IsChecked == false && app.Settings.Player.Subtitles,
                "Preselected off changed the global option or the drawer did not reflect it.");
            Click(ui.CloseDrawer);
            long load = player.State.LoadId;
            Click(ui.Next);
            await UntilAsync(() => player.State.LoadId != load && player.State.Started &&
                player.State.Tracks.Any(t => t is { Type: "audio", Selected: true, External: false, FfmpegIndex: 1 }),
                "The next episode inherited the external audio track.");
            Click(ui.Subtitle);
            Check(Named<CheckBox>(ui.DrawerItems, "显示字幕")?.IsChecked == true, "Subtitle off leaked to the next episode.");
        }
        finally
        {
            if (!closed.Task.IsCompleted) player.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        Console.WriteLine("PASS  Series target, authenticated external audio, subtitle off and next episode isolation.");
    }

    private static async Task CheckTranslationPlaybackAsync(MainWindow shell, Fixture fixture, int index)
    {
        fixture.Reports.Clear();
        int calls = fixture.Translations;
        Click(Named<Button>(shell.Page, "播放 S01E01")!);
        await UntilAsync(() => Application.Current.Windows.OfType<PlayerWindow>().Any(), "Translated episode did not open.");
        var player = Application.Current.Windows.OfType<PlayerWindow>().Single();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.Closed += (_, _) => closed.TrySetResult();
        try
        {
            await UntilAsync(() => player.State.Tracks.Any(t => t.Translated && t.Selected) &&
                player.State.Tracks.Any(t => t.Secondary && t.External == (index == 9)), "Preselected AI translation was not applied.");
            var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
            Click(ui.Toggle);
            await UntilAsync(() => player.State.Paused && fixture.Reports.Any(r => r.SubtitleIndex == index),
                "Emby did not receive the original subtitle index.");
            Check(fixture.Request.SubtitleIndex == index && fixture.Translations == calls + 1, "Wrong source or duplicate model call.");
            long load = player.State.LoadId;
            Click(ui.Next);
            await UntilAsync(() => player.State.LoadId != load && player.State.Started &&
                player.State.Tracks.Any(t => t.Type == "sub" && t.External), "Next episode unavailable.");
            Check(!player.State.Tracks.Any(t => t.Translated) && fixture.Translations == calls + 1, "Translation leaked to next episode.");
            if (index == 9)
            {
                // No request on autoplay. Explicitly select the same text track for the new episode.
                Click(ui.Subtitle);
                var external = player.State.Tracks.Single(t => t.Type == "sub" && t.External);
                Click(Named<Button>(ui.DrawerItems, external.Label)!);
                await UntilAsync(() => player.State.Tracks.Any(t => t.Type == "sub" && t.External && t.Selected),
                    "Unable to select the next source track.");
                Click(ui.Subtitle);
                Named<CheckBox>(ui.DrawerItems, "在线字幕翻译")!.IsChecked = true;
                await UntilAsync(() => player.State.Tracks.Any(t => t.Translated && t.Selected),
                    "Next episode did not reuse the series vocabulary.");
                Check(fixture.Translations == calls + 2 && fixture.ReusedVocabulary, "Missing series vocabulary.");
            }
        }
        finally
        {
            if (!closed.Task.IsCompleted) player.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        Console.WriteLine($"PASS  Emby translation · stream {index}, context, reporting and next episode isolation.");
    }

    private static async Task CheckEngineAsync(string input)
    {
        await using var player = new MpvPlayer(0, new() { Mute = true, AudioLanguages = "eng", SubtitleLanguages = "zho" });
        await player.LoadAsync(input, 0, new InitialTracks(2, 3, true), default);
        Check(player.Snapshot.Tracks.Any(t => t is { Type: "audio", FfmpegIndex: 2, Selected: true }) &&
            player.Snapshot.Tracks.Any(t => t is { Type: "sub", FfmpegIndex: 3, Selected: true }),
            "Manual ffmpeg indices were not selected before playback.");
        await player.LoadAsync(input, 0, new InitialTracks(null, null, false), default);
        Check(await player.GetAsync("sub-visibility") == "no", "Subtitle off was ignored.");
        await player.LoadAsync(input, 0, new InitialTracks(null, null, null), default);
        Check(await player.GetAsync("sub-visibility") == "yes" &&
            player.Snapshot.Tracks.Any(t => t is { Type: "audio", FfmpegIndex: 1, Selected: true }) &&
            player.Snapshot.Tracks.Any(t => t is { Type: "sub", FfmpegIndex: 4, Selected: true }),
            "The next episode inherited the previous file's tracks or visibility.");
        Console.WriteLine("PASS  Native embedded audio/subtitle selection, off and language preferences across loads.");
    }

    private static async Task CheckPlaybackAsync(MainWindow shell, Fixture fixture, PlayerServices app)
    {
        Click(Named<Button>(shell.Page, "立即播放")!);
        await UntilAsync(() => Application.Current.Windows.OfType<PlayerWindow>().Any(), "Player did not open.");
        var player = Application.Current.Windows.OfType<PlayerWindow>().Single();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.Closed += (_, _) => closed.TrySetResult();
        try
        {
            await UntilAsync(() => player.State.Tracks.Any(t => t is { Type: "sub", Selected: true, External: true })
                && fixture.Reports.Contains(new(2, 9)), "External subtitle and chosen audio were not reported.");
            Check(fixture.Request == new StreamSelection(2, 9), "PlaybackInfo omitted the selected indices.");
            var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
            Click(ui.Toggle);
            await UntilAsync(() => player.State.Paused, "Could not pause the sample.");
            Click(ui.Subtitle);
            var toggle = Named<CheckBox>(ui.DrawerItems, "显示字幕");
            Check(toggle?.IsChecked == true && !app.Settings.Player.Subtitles, "Preselection changed the global default.");
            toggle!.IsChecked = false;
            await UntilAsync(() => fixture.Reports.Contains(new(2, -1)), "Hiding subtitles did not update Emby.");
            var sub = player.State.Tracks.First(t => t.Type == "sub" && t.FfmpegIndex == 3 && !t.External);
            Click(Named<Button>(ui.DrawerItems, sub.Label)!);
            await UntilAsync(() => fixture.Reports.Contains(new(2, 3)), "Switching to an embedded caption failed.");
            Click(ui.Audio);
            var sound = player.State.Tracks.First(t => t.Type == "audio" && t.FfmpegIndex == 1);
            Click(Named<Button>(ui.DrawerItems, sound.Label)!);
            await UntilAsync(() => fixture.Reports.Contains(new(1, 3)), "Switching audio did not update Emby.");
            Check(!app.Settings.Player.Subtitles, "A file-local subtitle override leaked to the profile.");
        }
        finally
        {
            if (!closed.Task.IsCompleted) player.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        Console.WriteLine("PASS  Play action, real mpv sidecar, audio, subtitle visibility and live track changes.");
    }

    private static async Task CheckReportsAsync(PlayerServices app, LibrarySource server, Fixture fixture)
    {
        var entry = PlayItem.FromEmby(server, fixture.Movie) with { Version = "original", Streams = new(2, 9) };
        await using var session = new MediaSession(app, entry);
        await session.PrepareAsync(default);
        Check(fixture.Request == entry.Streams && session.Subtitles.Single().Index == 9, "Playback negotiation failed.");
        session.LinkSubtitle(11, 9);
        var state = new PlaybackSnapshot
        {
            Loaded = true,
            Started = true,
            Position = 3,
            Duration = 400,
            Tracks = [new(1, "audio", "", "", "aac", true, false, 2), new(11, "sub", "", "", "srt", true, true, 0)]
        };
        session.Tick(state, 1);
        await UntilAsync(() => fixture.Reports.Contains(new(2, 9)), "Start report used mpv track IDs.");
        session.SubtitlesEnabled = false;
        session.Tick(state, 2);
        await UntilAsync(() => fixture.Reports.Contains(new(2, -1)), "Disabled subtitle report failed.");
    }

    private sealed class Fixture(HttpMessageHandler inner, byte[] video) : DelegatingHandler(inner)
    {
        internal string Video { get; set; } = "";
        internal string Captions { get; set; } = "";
        internal string Audio { get; set; } = "";
        internal StreamSelection Request { get; private set; }
        internal int Translations;
        internal bool ReusedVocabulary;
        internal ConcurrentQueue<StreamSelection> Reports { get; } = new();
        internal MediaItem Movie => new()
        {
            Id = "Movie-1",
            Name = "潮汐以外",
            Type = "Movie",
            ProductionYear = 2026,
            CommunityRating = 8.2,
            Genres = ["剧情", "科幻"],
            RunTimeTicks = TimeSpan.FromMinutes(95).Ticks,
            ImageTags = new() { ["Primary"] = "fixture", ["Logo"] = "fixture" },
            BackdropImageTags = ["fixture"],
            Overview = "海面上浮现一颗陌生的星球。独自守在观测站的探险家，收到了一段来自群山背后的无线电信号。",
            MediaSources =
            [
                new()
                {
                    Id = "original", Name = "原始版本", Container = "mkv", Bitrate = 18_000_000, Size = 4L << 30,
                    DirectStreamUrl = Video, DefaultAudioStreamIndex = 1,
                    MediaStreams =
                    [
                        new() { Type = "Video", Index = 0, Codec = "h264", Width = 1920, BitDepth = 8, VideoRange = "SDR" },
                        new() { Type = "Audio", Index = 1, Language = "eng", Codec = "aac", ChannelLayout = "stereo" },
                        new() { Type = "Audio", Index = 2, Language = "zho", Codec = "aac", ChannelLayout = "stereo" },
                        new() { Type = "Subtitle", Index = 3, Language = "eng", Codec = "subrip",
                            DeliveryMethod = "External", DeliveryUrl = Captions },
                        new() { Type = "Subtitle", Index = 4, Language = "zho", Codec = "subrip" },
                        new() { Type = "Subtitle", Index = 9, Language = "zh-Hans", Codec = "srt", IsExternal = true,
                            DisplayTitle = "简体中文", DeliveryUrl = Captions }
                    ]
                },
                new() { Id = "alternate", Name = "剧场版", Bitrate = 25_000_000, MediaStreams = [
                    new() { Type = "Video", Width = 3840, ExtendedVideoType = "DolbyVision", ColorTransfer = "pq" },
                    new() { Type = "Audio", Index = 2, Language = "jpn", Codec = "ac3" }] }
            ]
        };

        private MediaItem Episode(int number, bool summary) => new()
        {
            Id = $"Episode-{number}",
            Type = "Episode",
            Name = number == 1 ? "涨潮之前" : "越过山脊",
            SeriesName = "星环观测站",
            SeriesId = "Series-1",
            SeasonId = "Season-1",
            IndexNumber = number,
            ParentIndexNumber = 1,
            RunTimeTicks = TimeSpan.FromMinutes(45).Ticks,
            ImageTags = new() { ["Primary"] = "fixture" },
            MediaSources = summary ? null : [new MediaSource
            {
                Id = "episode", Container = "mkv", DirectStreamUrl = Video,
                MediaStreams = [.. Movie.MediaSources![0].MediaStreams!, new()
                {
                    Type = "Audio", Index = 7, Language = "jpn", Codec = "pcm_s16le", DisplayTitle = "日语配音",
                    IsExternal = true, DeliveryUrl = Audio
                }]
            }]
        };

        private static byte[] Silence()
        {
            const int length = 6 * 8000 * 2;
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write("RIFF"u8);
            writer.Write(36 + length);
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(8000);
            writer.Write(16000);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write("data"u8);
            writer.Write(length);
            writer.Write(new byte[length]);
            return stream.ToArray();
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (request.RequestUri.Host == "translation.invalid")
            {
                Check(request.Headers.Authorization?.Parameter == "fixture-key" && !request.Headers.Contains("X-Emby-Token"),
                    "Emby authorization leaked to the model.");
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                using var prompt = JsonDocument.Parse(body.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
                string context = prompt.RootElement.GetProperty("background").GetString()!;
                Check(context.Contains("星环观测站") && (context.Contains("S01E01") || context.Contains("S01E02")) && !context.Contains("127.0.0.1"),
                    "Missing episode background or leaked playback address.");
                if (context.Contains("S01E02"))
                    ReusedVocabulary = prompt.RootElement.GetProperty("glossary").GetProperty("Robin").GetString() == "罗宾" &&
                        prompt.RootElement.GetProperty("previous").GetArrayLength() == 0;
                Interlocked.Increment(ref Translations);
                const string content = """{"translations":[{"id":1,"text":"你好，罗宾。"}],"terms":[{"source":"Robin","target":"罗宾"}]}""";
                return new() { Content = JsonContent.Create(new { choices = new[] { new { message = new { content } } } }) };
            }
            if (path == "/emby/Users/fixture/Items/Movie-1") return new() { Content = JsonContent.Create(Movie) };
            if (path == "/emby/Shows/Series-1/Episodes")
                return new() { Content = JsonContent.Create(new ItemPage { Items = [Episode(1, true), Episode(2, true)] }) };
            if (path is "/emby/Users/fixture/Items/Episode-1" or "/emby/Users/fixture/Items/Episode-2")
            {
                await Task.Delay(30, ct);
                return new() { Content = JsonContent.Create(Episode(path[^1] - '0', false)) };
            }
            if (path.EndsWith("/PlaybackInfo", StringComparison.Ordinal) || path.StartsWith("/emby/Sessions/Playing", StringComparison.Ordinal))
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(ct));
                int? Field(string key) => body.RootElement.TryGetProperty(key, out var value) ? value.GetInt32() : null;
                var choice = new StreamSelection(Field("AudioStreamIndex"), Field("SubtitleStreamIndex"));
                if (path.EndsWith("/PlaybackInfo", StringComparison.Ordinal))
                {
                    Request = choice;
                    var media = path.Contains("Episode-") ? Episode(1, false) : Movie;
                    return new() { Content = JsonContent.Create(new { media.MediaSources }) };
                }
                Reports.Enqueue(choice);
                return new(HttpStatusCode.NoContent);
            }
            if (path is not ("/movie.mkv" or "/external.srt" or "/external.wav")) return await base.SendAsync(request, ct);
            var bytes = path == "/movie.mkv" ? video : path == "/external.wav" ? Silence() :
                Encoding.UTF8.GetBytes("1\n00:00:00,010 --> 00:00:05,980\nHello, Robin.\n\n");
            var range = request.Headers.Range?.Ranges.FirstOrDefault();
            int start = (int)(range?.From ?? 0), end = (int)Math.Min(range?.To ?? bytes.Length - 1, bytes.Length - 1);
            if (start > end) return new(HttpStatusCode.RequestedRangeNotSatisfiable);
            var response = new HttpResponseMessage(range == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            { Content = new ByteArrayContent(bytes, start, end - start + 1) };
            response.Content.Headers.ContentType = new(path == "/movie.mkv" ? "video/x-matroska" :
                path == "/external.wav" ? "audio/wav" : "application/x-subrip");
            if (range != null) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, bytes.Length);
            response.Headers.AcceptRanges.Add("bytes");
            return response;
        }
    }

    private static T? Named<T>(DependencyObject root, string name) where T : DependencyObject =>
        Program.Descendants<T>(root).FirstOrDefault(c => AutomationProperties.GetName(c) == name);
    private static void Click(Button target) => target.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static async Task UntilAsync(Func<bool> condition, string message)
    {
        long started = Environment.TickCount64;
        while (!condition())
        {
            if (Environment.TickCount64 - started > 12000) throw new TimeoutException(message);
            await Task.Delay(20);
        }
    }
}
