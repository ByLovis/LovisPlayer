using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Desktop.Services;
using LovisPlayer.Playback;

namespace LovisPlayer.UiTests;

/// <summary>Four new players share only a temporary profile. The first launch has an empty app shader cache.</summary>
internal static class VideoGlassPerformanceTests
{
    internal static async Task RunAsync(string fixtureDirectory)
    {
        string clip = PlayerPerformanceTests.EnduranceClip(fixtureDirectory);
        var root = Directory.CreateTempSubdirectory("LovisPlayer-GlassPerf-");
        try
        {
            string cache = Path.Combine(root.FullName, "gpu-cache");
            int Files() => Directory.Exists(cache) ? Directory.EnumerateFiles(cache, "*", SearchOption.AllDirectories).Count() : 0;
            for (int run = 1; run <= 4; run++)
            {
                using var app = new PlayerServices(root.FullName, new HttpClient(new LibraryHandler()));
                app.Settings.Player = new PlaybackOptions { Mute = true, Volume = 0, Resume = false };
                app.Settings.KeepHistory = app.Settings.ReportProgress = app.Settings.Danmaku.Enabled = false;
                app.Settings.Danmaku.AutoLoad = false;
                app.Settings.Appearance = run == 3 ? GlassAppearance.Lightweight : GlassAppearance.Automatic;
                int before = Files();
                string result = await MeasureAsync(app, clip);
                Console.WriteLine($"  {run}. {app.Settings.Appearance}{(run == 1 ? " (cold profile)" : "")} · {result} · " +
                    $"gpu-cache {before} → {Files()} files");
            }
            Console.WriteLine("PASS  4K60 PQ output stable and video glass detached with the HUD. Timings are observations only.");
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task<string> MeasureAsync(PlayerServices app, string clip)
    {
        double width = Math.Min(1920, Math.Min(SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight * 16 / 9));
        var player = new PlayerWindow(app, [new("4K60 PQ", clip) { IsTest = true }], 0)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowInTaskbar = false,
            ShowActivated = false,
            Left = -26000,
            Top = -26000,
            Width = width,
            Height = width * 9 / 16
        };
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.Closed += (_, _) => closed.TrySetResult();
        try
        {
            var display = PlayerPerformanceTests.PreparePrimary(player);
            var clock = Stopwatch.StartNew();
            player.Show();
            var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
            async Task WaitAsync(double seconds, bool hidden = false)
            {
                // Changed events are throttled. Read the already published snapshot without polling libmpv.
                while (player.State is not { Started: true } state || state.Position <= seconds ||
                    hidden && (ui.Bottom.IsVisible || ui.FormatBadges.IsVisible))
                {
                    if (closed.Task.IsCompleted || ui.ErrorButtons.IsVisible || clock.Elapsed.TotalSeconds > 45)
                        throw new TimeoutException($"Glass probe stalled at {player.State.Position:F2}s.");
                    await Task.Delay(seconds == 0 ? 5 : 20);
                }
            }

            await WaitAsync(0);
            double startMs = clock.Elapsed.TotalMilliseconds;
            var engine = (MpvPlayer)typeof(PlayerWindow).GetProperty("Engine", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(player)!;
            // Give cold starts the same HUD lifetime as subsequent launches.
            player.Reveal();
            await WaitAsync(1.5);
            PlayerPerformanceTests.CheckPrimary(player, ui, display);
            var start = player.State;
            var info = start.Diagnostics;
            if (start.Duration is < 99.9 or > 100.1 || start.Tracks.Count != 1 || start.Tracks[0].Type != "video" ||
                info.Resolution != "3840 × 2160" || info.Fps is < 59.9 or > 60.1 || info.InputTransfer != "pq" ||
                info.Codec != "HEVC" || !info.InputColor.Contains("BT.2020"))
                throw new InvalidDataException("Expected the local silent 100 s 4K60 HEVC PQ fixture.");
            bool gpu = info.Renderer.StartsWith("gpu-next", StringComparison.Ordinal);
            bool limited = player.VideoGlassCooling;
            bool enabled = gpu && LiquidGlass.CanIlluminate(ui) && !limited;
            var shown = await ReadAsync(engine);
            if (gpu && shown.Target == null) throw new InvalidOperationException("Missing gpu-next color target.");
            if (!ui.Bottom.IsVisible || !ui.TopBar.IsVisible || (enabled ? shown.Average == null : !shown.Detached))
                throw new InvalidOperationException($"Unexpected glass state with HUD visible. {info.Renderer}, {shown}.");
            await WaitAsync(4.1, hidden: true);
            PlayerPerformanceTests.CheckPrimary(player, ui, display);
            var clean = await ReadAsync(engine);
            var end = player.State;
            if (ui.TopBar.IsVisible || !clean.Detached || clean.Target != shown.Target || clean.Decoder != shown.Decoder ||
                end.LoadId != start.LoadId || end.Diagnostics.OutputColor != info.OutputColor || end.Diagnostics.Renderer != info.Renderer)
                throw new InvalidOperationException($"Hidden HUD changed output or retained a shader. {shown} → {clean}.");
            string cost = shown.Average is long ns ? $"{ns} ns ({ns / 1_000_000d:F4} ms)" :
                limited ? "off (frame drops)" : app.Settings.Appearance == GlassAppearance.Lightweight ? "off (lightweight)" : "off (graphics or OS fallback)";
            return $"Show → started + advancing {startMs:F1} ms · Tier {RenderCapability.Tier >> 16} · " +
                $"{info.Renderer} {start.Viewport.Width}×{start.Viewport.Height} · {shown.Decoder} · Windows HDR {display.HdrEnabled} · " +
                $"{shown.Target ?? info.OutputColor} · glass avg {cost} · hidden off · dropped {end.Diagnostics.DroppedFrames} at {end.Position:F2}s";
        }
        finally
        {
            if (!closed.Task.IsCompleted) player.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(12));
        }
    }

    internal readonly record struct Sample(string? Target, string Decoder, long? Average, bool Detached);

    internal static async Task<Sample> ReadAsync(MpvPlayer engine)
    {
        var data = await Task.WhenAll(engine.GetAsync("vo-passes"), engine.GetAsync("glsl-shaders"),
            engine.GetAsync("glsl-shader-opts"), engine.GetAsync("video-target-params/gamma"),
            engine.GetAsync("video-target-params/primaries"), engine.GetAsync("video-target-params/pixelformat"),
            engine.GetAsync("hwdec-current")).WaitAsync(TimeSpan.FromSeconds(5));
        long? average = null;
        if (data[0] is { Length: > 0 } json)
        {
            using var doc = JsonDocument.Parse(json);
            // A redraw can retain older statistics. Sample only newly presented video frames.
            foreach (var pass in doc.RootElement.GetProperty("fresh").EnumerateArray())
                if (pass.GetProperty("desc").GetString()?.Contains("LovisPlayer video glass", StringComparison.Ordinal) == true)
                    average = pass.GetProperty("avg").GetInt64();
        }
        bool detached = average == null && string.IsNullOrEmpty(data[1]) && data[2] is null or "" or "lv_frame=0";
        string? target = data[3..6].Any(string.IsNullOrEmpty) ? null : $"{data[3]} / {data[4]} / {data[5]}";
        return new(target, data[6] is null or "" or "no" ? "software decode" : data[6]!, average, detached);
    }
}
