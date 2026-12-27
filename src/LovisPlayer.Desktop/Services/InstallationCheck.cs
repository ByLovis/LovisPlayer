using System.Diagnostics;
using LovisPlayer.Playback;

namespace LovisPlayer.Desktop.Services;

/// <summary>
/// A portable installation can be checked from PowerShell without opening the user's
/// profile, contacting a server or forwarding a launch to an existing player.
/// </summary>
internal static class InstallationCheck
{
    internal static async Task<int> RunAsync()
    {
        string sample = Path.Combine(AppContext.BaseDirectory, "Assets", "HDR10.mp4");
        if (!File.Exists(sample)) return 2;
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "libmpv-2.dll"))) return 3;
        string loader = Path.Combine(AppContext.BaseDirectory, "vulkan-1.dll");
        if (!File.Exists(loader)) return 7;
        try
        {
            // The external GPU source is optional at playback but required in an intact package.
            var shader = new FileInfo(Path.Combine(AppContext.BaseDirectory, "Assets", "VideoGlass.glsl"));
            if (!shader.Exists || shader.Length == 0) return 4;
            // Resolve the compiled presentation resources, without showing an HWND.
            _ = new LensEffect();
            var view = new PlayerOverlay();
            try
            {
                view.LayerRoot.Measure(new Size(1280, 720));
                view.LayerRoot.Arrange(new Rect(0, 0, 1280, 720));
                if (view.Timeline.ActualWidth <= 0 || view.Toggle.Template == null) return 4;
            }
            finally { view.Close(); }
        }
        catch (Exception) { return 4; }

        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var engine = new MpvPlayer(0, new PlaybackOptions { Mute = true });
            await engine.LoadAsync(sample, cancellationToken: limit.Token);
            // A machine with Vulkan installed must not hide an incomplete package.
            using var current = Process.GetCurrentProcess();
            if (!current.Modules.Cast<ProcessModule>().Any(module =>
                string.Equals(module.FileName, loader, StringComparison.OrdinalIgnoreCase))) return 7;
            while (engine.Snapshot is not { Started: true, Position: > .12, Diagnostics.InputTransfer: "pq" })
                await Task.Delay(25, limit.Token);
            await engine.StopAsync().WaitAsync(limit.Token);
            return 0;
        }
        catch (OperationCanceledException) { return 5; }
        catch (Exception) { return 6; }
    }
}
