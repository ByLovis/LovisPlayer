using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Services;
using LovisPlayer.Playback;

namespace LovisPlayer.UiTests;

/// <summary>Optional end-to-end check of the unzipped offline sample kit.</summary>
internal static class SamplePackTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    internal static async Task RunAsync(string directory)
    {
        var profile = Directory.CreateTempSubdirectory("LovisPlayer-samples-");
        try
        {
            using var services = new PlayerServices(profile.FullName, new HttpClient(new LibraryHandler()));
            services.Settings.Player.Mute = true;
            services.Settings.ReportProgress = services.Settings.KeepHistory = false;
            var folder = new LibrarySource { Kind = SourceKind.Folder, Address = Path.GetFullPath(directory) };
            var files = await services.Files.BrowseAsync(folder);
            var videos = files.Where(f => f.IsPlayable).ToList();
            Check(videos.Count is >= 3 and <= 8 &&
                  (await services.Files.ReadMetadataAsync(folder, videos[0]))?.Name == "章节与双字幕",
                  "Chapter demo or NFO missing.");
            var source = new LibrarySource { Kind = SourceKind.Playlist, Address = Path.Combine(folder.Address, "连续播放.m3u") };
            var list = await services.Files.BrowseAsync(source);
            Check(list.Select(x => x.Name).SequenceEqual(videos.Select(x => x.Name)),
                "The playlist and sample filenames don't match.");
            foreach (var item in list)
            {
                var path = (await services.Files.ResolveAsync(source, item.Path)).Address;
                Check(string.Equals(path, Path.Combine(folder.Address, item.Name), StringComparison.OrdinalIgnoreCase),
                    "The sample playlist points outside its folder.");
            }
            Console.WriteLine($"PASS  Sample folder, NFO, relative M3U and {list.Count} local media files.");
            await PlayAsync(services, list.Select(entry => PlayItem.FromEntry(source, entry)).ToArray());
        }
        finally { profile.Delete(recursive: true); }
    }

    private static async Task PlayAsync(PlayerServices services, IReadOnlyList<PlayItem> queue)
    {
        var player = new PlayerWindow(services, queue, 0)
        {
            Width = 1070,
            Height = 640,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -25000,
            Top = -25000,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.Closed += (_, _) => closed.TrySetResult();
        player.Show();
        try
        {
            var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
            var engine = (MpvPlayer)typeof(PlayerWindow).GetProperty("Engine", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(player)!;
            async Task UntilAsync(Func<bool> ready, string reason)
            {
                var timer = Stopwatch.StartNew();
                while (!ready())
                {
                    Check(!closed.Task.IsCompleted && !ui.ErrorButtons.IsVisible && timer.Elapsed < Timeout, reason);
                    await Task.Delay(35);
                }
            }
            await UntilAsync(() => ui.AcceptSkip.IsVisible && ui.Danmaku.Count == 0 && engine.Snapshot.Chapters.Count == 4,
                "The sample did not display its opening prompt or unexpectedly loaded comments.");
            var first = engine.Snapshot;
            Check(first.Tracks.Count(t => t.Type == "audio") == 2 && first.Tracks.Count(t => t.Type == "sub") == 2 &&
                  first.Chapters.Select(c => c.Name).SequenceEqual(["片头", "正片", "片尾", "彩蛋"]),
                "The sample's track or chapter labels changed.");
            ui.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(ui),
                Environment.TickCount, Key.Enter)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            await UntilAsync(() => engine.Snapshot is { Position: >= 5.9 and < 8, Seeking: false } &&
                ui.Timeline.Value is >= 5.9 and < 8 && !ui.Skip.IsVisible, "Opening skip failed.");
            Console.WriteLine($"PASS  Sample tracks, four chapters, opening skip to {ui.Timeline.Value:0.00}s.");
            await UntilAsync(() => ui.AcceptSkip.IsVisible && engine.Snapshot.Position is >= 20 and < 26,
                "Missing end credits prompt.");
            Check(!ui.Bottom.IsVisible, "The skip prompt kept the controls awake.");
            ui.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
            { RoutedEvent = Mouse.PreviewMouseMoveEvent });
            Check(ui.Bottom.IsVisible && Math.Abs(ui.Timeline.Value - engine.Snapshot.Position) < .2,
                "Revealing the timeline displayed a stale position.");
            ui.AcceptSkip.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => engine.Snapshot is { Position: >= 25.9 and < 28, Seeking: false } &&
                ui.Timeline.Value is >= 25.9 and < 28 && !ui.Skip.IsVisible &&
                engine.Snapshot.LoadId == first.LoadId, "Skipping credits did not preserve the bonus chapter.");
            Console.WriteLine($"PASS  Credits skip to {ui.Timeline.Value:0.00}s with the bonus chapter intact.");

            var lastId = first.LoadId;
            foreach (var item in queue.Skip(1))
            {
                await UntilAsync(() => ui.NameLabel.Text == item.Title && engine.Snapshot.Loaded &&
                    engine.Snapshot.LoadId != lastId && ui.Timeline.Value is > .5 and < 5 &&
                    !string.IsNullOrEmpty(engine.Snapshot.Diagnostics.InputColor), "Sample auto-advance stalled.");
                var state = engine.Snapshot;
                Check(ui.Danmaku.Count == 0 && state.Muted, "Comments leaked into the next item or audio was unmuted.");
                Check(ui.Buffered.Visibility == Visibility.Collapsed && ui.Buffered.Width == 0,
                    "A local sample showed the network prefetch track.");
                if (item.Title.Contains("4K60", StringComparison.Ordinal))
                    Check(state.Diagnostics.InputColor.Contains("PQ") && state.Diagnostics.Resolution.Contains("3840"),
                        "The 4K60 PQ sample was not recognized.");
                if (item.Title.Contains("HLG", StringComparison.Ordinal))
                    Check(state.Diagnostics.InputColor.Contains("HLG"), "The HLG sample was not recognized.");
                if (item.Path.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
                    Check(state.Chapters.Count == 2, "The disc image is missing a chapter.");
                string? expected = item.Title[..2] switch
                {
                    "06" => "Dolby Digital",
                    "07" => "Dolby Digital Plus",
                    "08" => "DTS",
                    _ => null
                };
                if (expected != null)
                {
                    var badges = ui.FormatBadges.Children.OfType<Border>().Select(AutomationProperties.GetName);
                    Check(ui.FormatBadges.IsVisible && badges.SequenceEqual(["片源 HDR", "音轨 " + expected]),
                        "Incorrect audio badge.");
                    await UntilAsync(() => !ui.FormatBadges.IsVisible && ui.Timeline.Value < 5, "Audio format badge did not expire.");
                    Console.WriteLine($"PASS  Video and audio badges for HDR / {expected}.");
                }
                lastId = state.LoadId;
                Console.WriteLine($"PASS  Auto-advance to {item.Title}, {state.Diagnostics.Resolution}, {state.Chapters.Count} chapters.");
            }
            await closed.Task.WaitAsync(Timeout);
            Check(!ui.IsVisible, "The sample player was still visible after the last item.");
            Console.WriteLine("PASS  Sample queue completed and closed.");
        }
        finally
        {
            if (!closed.Task.IsCompleted) player.Close();
            await closed.Task.WaitAsync(Timeout);
        }
    }

    private static void Check(bool passed, string reason)
    {
        if (!passed) throw new InvalidOperationException(reason);
    }
}
