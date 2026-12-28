using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Controls;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Services;
using LovisPlayer.Playback;

namespace LovisPlayer.UiTests;

internal static partial class Program
{
    internal static async Task CacheSettingsChecksAsync()
    {
        int[] tiers = [256, 512, 1024, 2048, 4096, 8192];
        var root = Directory.CreateTempSubdirectory("LovisPlayer-cache-settings-");
        try
        {
            var fresh = new SettingsStore(root.FullName);
            if (fresh.LoadWarning != null || fresh.Value.Player is not { BufferMb: 1024, DiskCache: true, PreloadNextEpisode: false })
                throw new TestFailure("Unexpected cache or preloading defaults.");

            // Old profiles have a numeric limit and no disk preference.
            foreach (var (oldSize, expected) in new[] { (192, 256), (256, 256), (1024, 1024) })
            {
                var data = JsonSerializer.SerializeToUtf8Bytes(new { Player = new { BufferMb = oldSize } });
                File.WriteAllBytes(Path.Combine(root.FullName, "profile.bin"),
                    ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser));
                var restored = new SettingsStore(root.FullName);
                if (restored.LoadWarning != null || restored.Value.Player.BufferMb != expected || !restored.Value.Player.DiskCache)
                    throw new TestFailure($"Failed to migrate {oldSize} MiB to {expected} MiB.");
            }

            // Reopen once after the final selection to catch fallback to a smaller tier at startup.
            foreach (int initial in new[] { 1024, 8192 })
            {
                using var app = new PlayerServices(root.FullName);
                var shell = new MainWindow(app) { Width = 960, Height = 740 };
                OffscreenSheets.HideFromDesktop(shell);
                try
                {
                    shell.Show();
                    await Idle(shell);
                    await ClickAsync(shell, "设置");
                    await InvokeAsync(shell, FindButtons(shell.Page, "播放").Single());
                    var limit = Descendants<ComboBox>(shell.Page).Single(c => AutomationProperties.GetName(c) == "读取缓存上限");
                    var disk = Descendants<CheckBox>(shell.Page).Single(c => AutomationProperties.GetName(c) == "优先使用磁盘缓存");
                    var preload = Descendants<CheckBox>(shell.Page).Single(c => AutomationProperties.GetName(c) == "预载下一集");
                    if (!OffscreenSheets.Hidden(shell) || app.Store.LoadWarning != null ||
                        !disk.IsVisible || !disk.IsEnabled || disk.IsChecked != (initial == 1024) ||
                        !limit.IsVisible || !limit.IsEnabled || limit.SelectedIndex != Array.IndexOf(tiers, initial) ||
                        !limit.Items.Cast<string>().SequenceEqual(tiers.Select(n => $"{n} MiB")) || preload.IsChecked != false)
                        throw new TestFailure($"Unexpected cache choices or restored selection at {initial} MiB.");
                    // Disable on the first pass, then re-enable after reopening the shell.
                    bool enabled = initial == 8192;
                    disk.IsChecked = enabled;
                    await Idle(shell);
                    var toggled = new SettingsStore(root.FullName);
                    if (toggled.LoadWarning != null || toggled.Value.Player.DiskCache != enabled ||
                        app.Settings.Player.DiskCache != enabled || toggled.Value.Player.BufferMb != initial ||
                        toggled.Value.Player.PreloadNextEpisode || preload.IsChecked != false)
                        throw new TestFailure("Disk cache preference did not persist independently of the limit and preload.");
                    if (initial == 8192) continue;

                    for (int i = 0; i < tiers.Length; i++)
                    {
                        int mib = tiers[i];
                        limit.SelectedIndex = i;
                        await Idle(shell);
                        var saved = new SettingsStore(root.FullName);
                        var options = saved.Value.Player;
                        if (saved.LoadWarning != null || app.Settings.Player.BufferMb != mib || options.BufferMb != mib ||
                            options.CacheLimitMiB != mib || options.DiskCache || disk.IsChecked != false ||
                            options.PreloadNextEpisode || preload.IsChecked != false)
                            throw new TestFailure($"Selecting {mib} MiB failed to persist or changed cache preferences.");

                        // No loadfile command. Read the native option in bytes, including values above Int32.MaxValue.
                        await using var engine = new MpvPlayer(0, options);
                        string? actual = await engine.GetAsync("demuxer-max-bytes").WaitAsync(Timeout);
                        string expected = (mib * 1024L * 1024).ToString(CultureInfo.InvariantCulture);
                        Console.WriteLine($"  {mib} MiB: demuxer-max-bytes={actual}.");
                        if (actual != expected)
                            throw new TestFailure($"Expected {expected} native cache bytes for {mib} MiB, got {actual}.");
                    }
                }
                finally { shell.Close(); }
            }
            Console.WriteLine("PASS  Disk cache toggle, legacy profile defaults, restart and all six native mpv byte limits.");
        }
        finally { root.Delete(recursive: true); }
    }
}
