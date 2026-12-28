using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

internal static partial class Program
{
    private static async Task SourceThreadChecksAsync()
    {
        foreach (var (json, expected) in new[] { ("{}", 1), ("""{"PlaybackThreads":-1}""", 1), ("""{"PlaybackThreads":99}""", 8) })
            if (JsonSerializer.Deserialize<LibrarySource>(json)?.PlaybackThreads != expected)
                throw new TestFailure("Missing or out-of-range playback thread count was not normalized.");

        // These are settings only. Never open a source, submit credentials or activate a server on startup.
        var profile = Directory.CreateTempSubdirectory("LovisPlayer-source-threads-");
        using var sheets = new OffscreenSheets();
        try
        {
            var initial = new SettingsStore(profile.FullName);
            initial.Value.SidebarCollapsed = false;
            initial.Value.Sources =
            [
                new() { Kind = SourceKind.Emby, Name = "影院甲", Address = "https://cinema.invalid/", UserId = "a", Secret = "unused" },
                new() { Kind = SourceKind.Emby, Name = "影院乙", Address = "https://cinema.invalid/", UserId = "b", Secret = "unused" },
                new() { Kind = SourceKind.PikPak, Name = "网盘甲", Address = "https://drive.invalid/", UserId = "c" },
                new() { Kind = SourceKind.WebDav, Name = "远程目录", Address = "https://dav.invalid/" },
                new() { Kind = SourceKind.OpenList, Name = "挂载网关", Address = "https://files.invalid/" },
                new() { Kind = SourceKind.Playlist, Name = "网络列表", Address = "https://media.invalid/list.m3u" },
                new() { Kind = SourceKind.Folder, Name = "本地目录甲", Address = profile.FullName },
                new() { Kind = SourceKind.Folder, Name = "共享目录甲", Address = @"\\files.invalid\share" }
            ];
            initial.Save();
            int[] selected = [8, 2, 4, 3, 5, 6, 1, 1];

            for (int pass = 0; pass < 2; pass++)
            {
                using var services = new PlayerServices(profile.FullName);
                var shell = new MainWindow(services) { Width = 852, Height = 838 };
                OffscreenSheets.HideFromDesktop(shell);
                try
                {
                    shell.Show();
                    await Idle(shell);
                    if (pass == 1) services.Select(services.Settings.Sources[0]); // Include the current-server badge.
                    await ClickAsync(shell, "媒体源");
                    if (!OffscreenSheets.Hidden(shell) || shell.WindowState != WindowState.Normal || shell.ActualWidth > 855)
                        throw new TestFailure("Expected an offscreen, narrow, non-maximized window.");

                    var sources = services.Settings.Sources;
                    if (sources.Count != selected.Length) throw new TestFailure("Incomplete saved source list.");
                    for (int i = 0; i < sources.Count; i++)
                    {
                        var source = sources[i];
                        var row = shell.Page.Children.OfType<Border>().Single(r =>
                            Descendants<TextBlock>(r).Any(t => t.Text == source.Name));
                        var picker = ThreadPicker(row);
                        var edit = FindButtons(row, source.Kind switch
                        {
                            SourceKind.Emby => "重新登录",
                            SourceKind.PikPak => "重新授权",
                            _ => "编辑"
                        }).Single();
                        var open = FindButtons(row, source.Kind == SourceKind.Emby && source != services.Emby?.Server
                            ? "切换" : "打开").Single();
                        var remove = FindButtons(row, "移除").Single();
                        double right = 0;
                        foreach (var action in new FrameworkElement?[] { picker, open, edit, remove })
                        {
                            if (action == null) continue;
                            double x = action.TranslatePoint(default, row).X;
                            if (!action.IsVisible || !action.IsEnabled || action.ActualWidth < 20 || action.ActualHeight < 20 ||
                                x < right - 1 || x + action.ActualWidth > row.ActualWidth + 1)
                                throw new TestFailure($"Clipped or overlapping action for {source.Name}.");
                            right = x + action.ActualWidth;
                        }
                        if (source.Kind == SourceKind.Folder)
                        {
                            if (picker != null) throw new TestFailure("Thread picker on folder or SMB source.");
                            continue;
                        }
                        int expected = pass == 0 ? 1 : selected[i];
                        if (picker == null || picker.Items.Count != 8 || picker.SelectedIndex != expected - 1 ||
                            source.PlaybackThreads != expected)
                            throw new TestFailure($"Wrong playback thread count for {source.Name}.");
                        if (pass == 0)
                        {
                            picker.SelectedIndex = selected[i] - 1;
                            if (source.PlaybackThreads != selected[i]) throw new TestFailure("Source change was not applied.");
                        }
                        else
                        {
                            string title = source.Kind switch
                            {
                                SourceKind.Emby => "重新登录",
                                SourceKind.PikPak => "重新授权 PikPak",
                                SourceKind.Playlist => "编辑播放列表",
                                _ => "编辑" + source.TypeName
                            };
                            await AccountFlowTests.DialogAsync(shell, edit, title, form =>
                            {
                                var field = ThreadPicker(form.Body);
                                if (field == null || field.SelectedIndex != expected - 1)
                                    throw new TestFailure("Edit form lost its saved thread count.");
                                field.SelectedIndex = 0;
                                Fire(FindButtons(form, "取消").Single());
                                return Task.CompletedTask;
                            });
                            if (source.PlaybackThreads != expected) throw new TestFailure("Cancelled edit was applied.");
                        }
                    }
                    // Read the file before Close() can save settings on the window's behalf.
                    var saved = new SettingsStore(profile.FullName).Value.Sources;
                    if (!saved.Select(s => s.PlaybackThreads).SequenceEqual(selected))
                        throw new TestFailure("Per-source selections were not independently persisted.");
                }
                finally { shell.Close(); }
            }
        }
        finally { profile.Delete(recursive: true); }
        Console.WriteLine("PASS  Source thread limits, narrow layout, independent saves, reopening and edit cancellation.");

        static ComboBox? ThreadPicker(DependencyObject parent) =>
            Descendants<ComboBox>(parent).SingleOrDefault(c => AutomationProperties.GetName(c) == "播放线程数");
    }
}
