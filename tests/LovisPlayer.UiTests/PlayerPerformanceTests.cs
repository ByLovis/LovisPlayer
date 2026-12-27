using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Desktop.Services;
using LovisPlayer.Playback;

namespace LovisPlayer.UiTests;

/// <summary>Opt-in end-to-end playback measurements. Input queue timings measure dispatcher
/// responsiveness, not click-to-photon latency. Tests run offscreen by default or use
/// DWM-cloaked windows on the primary display. Neither reads back any video pixels.</summary>
internal static class PlayerPerformanceTests
{
    public static Task RunAsync(string fixtureDirectory) => RunAsync(fixtureDirectory, quick: false);
    public static Task RunHudAsync(string fixtureDirectory, bool endurance = false) =>
        RunAsync(fixtureDirectory, quick: !endurance, onPrimary: true);

    public static Task RunControlsAsync(string fixtureDirectory, bool onPrimary = false) =>
        RunAsync(fixtureDirectory, quick: false, controls: true, onPrimary: onPrimary);

    internal static string EnduranceClip(string fixtureDirectory)
    {
        string clip = Path.Combine(Path.GetFullPath(fixtureDirectory), "synthetic-pq-100s.mkv");
        if (clip.StartsWith(@"\\", StringComparison.Ordinal) ||
            new DriveInfo(Path.GetPathRoot(clip)!).DriveType == DriveType.Network || !File.Exists(clip))
            throw new InvalidDataException("Supply a local fixture from Test-Playback.ps1 -Endurance -FixturesOnly.");

        return clip;
    }

    private static async Task RunAsync(string fixtureDirectory, bool quick, bool controls = false, bool onPrimary = false)
    {
        string clip = EnduranceClip(fixtureDirectory);
        var root = Directory.CreateTempSubdirectory("LovisPlayer-measure-");
        try
        {
            using var app = new PlayerServices(root.FullName, new HttpClient(new LibraryHandler()));
            app.Settings.Player = new PlaybackOptions { Mute = true, Volume = 0, Resume = false };
            app.Settings.ReportProgress = app.Settings.KeepHistory = false;
            app.Settings.Danmaku.Enabled = true;
            app.Settings.Danmaku.AutoLoad = false;
            var player = new PlayerWindow(app, [new("4K60 运行测试", clip) { IsTest = true }], 0)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Width = onPrimary ? Math.Min(1920, SystemParameters.PrimaryScreenWidth) : 1920,
                Height = onPrimary ? Math.Min(1080, SystemParameters.PrimaryScreenHeight) : 1080,
                Left = -26000,
                Top = -26000,
                ShowInTaskbar = false,
                ShowActivated = false
            };
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.Closed += (_, _) => closed.TrySetResult();
            DisplayInfo? primary = null;
            try
            {
                if (onPrimary) primary = PreparePrimary(player);
                player.Show();
                var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
                var timeout = Stopwatch.StartNew();
                while (player.State.Position < 4 || ui.Bottom.IsVisible)
                {
                    if (timeout.Elapsed.TotalSeconds > (quick ? 8 : 18) || ui.ErrorButtons.IsVisible || closed.Task.IsCompleted)
                        throw new TimeoutException("The player did not enter uninterrupted playback.");
                    await Task.Delay(50);
                }
                var start = player.State;
                var info = start.Diagnostics;
                if (start.Duration is < 99.9 or > 100.1 || start.Tracks.Count != 1 || start.Tracks[0].Type != "video" ||
                    info.Resolution != "3840 × 2160" || info.Fps is < 59.9 or > 60.1 || info.InputTransfer != "pq" ||
                    info.Codec != "HEVC" || !info.InputColor.Contains("BT.2020"))
                    throw new InvalidDataException("Expected the synthetic 100 s 4K60 PQ fixture without audio.");
                Console.WriteLine($"  Overlay {ui.ActualWidth:F0} × {ui.ActualHeight:F0} DIP, {info.Renderer} · {info.Decoder}, " +
                    $"{info.OutputColor}. Dropped frames through warmup: {info.DroppedFrames}.");

                var engine = (MpvPlayer)typeof(PlayerWindow).GetProperty("Engine", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(player)!;
                var target = await ReadTargetAsync(engine);
                target.Check(info, primary);
                async Task AuditAsync(Stage stage)
                {
                    CheckTree(player, ui, stage, info);
                    if (primary != null) CheckPrimary(player, ui, primary);
                    CheckPlayback(start, player.State);
                    if (await ReadTargetAsync(engine) != target)
                        throw new InvalidOperationException($"The native render target or decoder changed during {stage}.");
                    if (stage is Stage.Hidden or Stage.Diagnostics && target.Vo == "gpu-next")
                    {
                        var lens = await VideoGlassPerformanceTests.ReadAsync(engine);
                        bool active = stage == Stage.Diagnostics && LiquidGlass.CanIlluminate(ui) && !player.VideoGlassCooling;
                        if (active ? lens.Average == null : !lens.Detached)
                            throw new InvalidOperationException($"Unexpected GPU video glass during {stage}. {lens}.");
                        Console.WriteLine($"  {stage} · native video glass " +
                            (lens.Average is long ns ? $"{ns / 1_000_000d:F4} ms" : player.VideoGlassCooling ? "detached (frame drops)" : "detached") + $" · {lens.Target}.");
                    }
                }

                // Tree traversal and native property queries stay outside timed intervals.
                await AuditAsync(Stage.Hidden);
                if (!quick) await CheckIdleAsync(ui);
                if (controls)
                {
                    player.Reveal();
                    await Task.Delay(200);
                    await AuditAsync(Stage.Transport);
                    await ExerciseTransportAsync(player, ui, false, paced: true);
                }
                else
                {
                    await MeasureAsync(player, ui, "Video", quick ? 1 : 20, false);
                    ui.Stats.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(quick ? 300 : 800);
                    await AuditAsync(Stage.Diagnostics);
                    await MeasureAsync(player, ui, "Diagnostics", quick ? 1.5 : 20, false);
                    ui.CloseDrawer.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                ui.Danmaku.SetComments(Enumerable.Range(0, 1200).Select(i =>
                    new DanmakuComment(i / 12d, $"环形轨道观测记录 {i:D4}  ·  夜航", i % 3 == 0 ? 0x76E7C7u : 0xFFFFFFu)).ToArray());
                await Task.Delay(220);
                await AuditAsync(Stage.Transport);
                if (!quick)
                {
                    await ExerciseTransportAsync(player, ui, true, paced: controls);
                    await AuditAsync(Stage.Transport);
                }
                await Task.Delay(quick ? 3650 : 4000);
                await AuditAsync(Stage.Hidden);
                await MeasureAsync(player, ui, "Danmaku", quick || controls ? 1 : 20, true);
                ui.Danmaku.Clear();
                await Task.Delay(quick ? 160 : 1200);
                await MeasureAsync(player, ui, "After clearing", quick || controls ? 1 : 12, false);
                await AuditAsync(Stage.Hidden);
            }
            finally
            {
                if (!closed.Task.IsCompleted) player.Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(12));
                if (primary != null && DisplayInfo.ForWindow(0) != primary)
                    throw new InvalidOperationException("The primary display changed during the HUD probe.");
            }
            Console.WriteLine("PASS  4K60 playback, vector controls, native glass, dense comments and stable output.");
        }
        finally { root.Delete(recursive: true); }
    }

    // Keep the same two real HWNDs and the ordinary player code path. Cloak each one
    // before Show and before moving to the primary monitor. Never change display settings.
    internal static DisplayInfo PreparePrimary(PlayerWindow player)
    {
        var display = DisplayInfo.ForWindow(0);
        if (!display.Detected) throw new InvalidOperationException("Cannot determine primary monitor HDR state.");
        var overlay = Application.Current.Windows.OfType<PlayerOverlay>().Single();
        foreach (var window in new Window[] { player, overlay })
        {
            window.ShowActivated = false;
            var hwnd = new WindowInteropHelper(window).EnsureHandle();
            int cloak = 1;
            if (DwmSetWindowAttribute(hwnd, 13, ref cloak, sizeof(int)) != 0 || !IsCloaked(hwnd))
                throw new InvalidOperationException("Could not cloak the HUD test windows before showing them.");
        }
        player.Left = player.Top = 0;
        return display;
    }

    internal static void CheckPrimary(PlayerWindow player, PlayerOverlay ui, DisplayInfo display)
    {
        var video = ((VideoHost)player.Content).Handle;
        var primary = MonitorFromPoint(default, 0);
        if (primary == 0 || MonitorFromWindow(video, 0) != primary || DisplayInfo.ForWindow(video) != display)
            throw new InvalidOperationException("The video host is not on the original primary display.");
        foreach (var window in new Window[] { player, ui })
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (window.ShowActivated || window.IsActive || !IsCloaked(hwnd) || MonitorFromWindow(hwnd, 0) != primary)
                throw new InvalidOperationException("A HUD probe window was exposed, active or on a different monitor.");
        }
    }

    private static bool IsCloaked(nint hwnd) => DwmGetWindowAttribute(hwnd, 14, out int state, sizeof(int)) == 0 && state != 0;

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(System.Drawing.Point point, uint flags);

    private static void CheckPlayback(PlaybackSnapshot baseline, PlaybackSnapshot current)
    {
        var initial = baseline.Diagnostics;
        var now = current.Diagnostics;
        if (!current.Loaded || !current.Started || current.Paused || current.Buffering || current.Seeking ||
            current.LoadId != baseline.LoadId || current.RestartCount != baseline.RestartCount ||
            now.Display != initial.Display || now.InputColor != initial.InputColor || now.OutputColor != initial.OutputColor ||
            now.Renderer != initial.Renderer || now.Decoder != initial.Decoder)
            throw new InvalidOperationException($"Unexpected playback transition at {current.Position:F2}s. " +
                $"Loaded {current.Loaded}, started {current.Started}, paused {current.Paused}, buffering {current.Buffering}, " +
                $"seeking {current.Seeking}, load {baseline.LoadId}→{current.LoadId}, restarts {baseline.RestartCount}→{current.RestartCount}, " +
                $"display {initial.Display}→{now.Display}, {initial.Decoder}→{now.Decoder}, " +
                $"{initial.Renderer}→{now.Renderer}, {initial.InputColor}→{now.InputColor}, {initial.OutputColor}→{now.OutputColor}.");
    }

    private readonly record struct Target(string Transfer, string Primaries, string Pixel, string Decoder, string Vo, string Gpu)
    {
        public void Check(PlaybackDiagnostics info, DisplayInfo? primary)
        {
            var decoder = Decoder is "" or "no" ? "软件解码" : Decoder;
            if (Transfer.Length == 0 || Primaries.Length == 0 || Pixel.Length == 0 ||
                !info.OutputColor.Contains(Transfer, StringComparison.OrdinalIgnoreCase) ||
                !info.OutputColor.Contains(Primaries, StringComparison.OrdinalIgnoreCase) ||
                !info.OutputColor.Contains(Pixel, StringComparison.OrdinalIgnoreCase) ||
                Vo.Length == 0 || !info.Renderer.Contains(Vo, StringComparison.OrdinalIgnoreCase) ||
                !info.Renderer.Contains(Gpu, StringComparison.OrdinalIgnoreCase) || decoder != info.Decoder)
                throw new InvalidOperationException($"Diagnostics disagree with the native output: {this}.");
            if (primary == null) return;
            Console.WriteLine($"  Primary · Windows HDR {(primary.HdrEnabled ? "on" : "off")} · {primary.BitsPerColor} bit · " +
                $"native {Transfer} / {Primaries} / {Pixel} · decoder {decoder}.");
            bool pq = Transfer == "pq" && Primaries == "bt.2020" && Pixel is "rgb10a2" or "rgb10_a2";
            bool linear = Transfer is "linear" or "scrgb" && Pixel is "rgba16hf" or "rgba16f";
            bool sdr = Primaries == "bt.709" && Transfer is "gamma2.2" or "srgb" or "bt.1886";
            if (info.Display != primary || Vo != "gpu-next" || !Gpu.Equals("d3d11", StringComparison.OrdinalIgnoreCase) ||
                !(primary.HdrEnabled ? pq || linear : sdr))
                throw new InvalidOperationException($"Unexpected primary-monitor D3D11 target: {this}.");
        }
    }

    private static async Task<Target> ReadTargetAsync(MpvPlayer engine)
    {
        var fields = await Task.WhenAll(engine.GetAsync("video-target-params/gamma"),
            engine.GetAsync("video-target-params/primaries"), engine.GetAsync("video-target-params/pixelformat"),
            engine.GetAsync("hwdec-current"), engine.GetAsync("current-vo"), engine.GetAsync("current-gpu-context"))
            .WaitAsync(TimeSpan.FromSeconds(2));
        return new(fields[0] ?? "", fields[1] ?? "", fields[2] ?? "", fields[3] ?? "", fields[4] ?? "", fields[5] ?? "");
    }

    private enum Stage { Hidden, Diagnostics, Transport }

    private static void CheckTree(PlayerWindow player, PlayerOverlay ui, Stage stage, PlaybackDiagnostics info)
    {
        if (player.Content is not VideoHost { Handle: not 0 } host || !ReferenceEquals(ui.Owner, player))
            throw new InvalidOperationException("The HUD no longer overlays a separate native video host.");
        if (ui.TransportShade.IsVisible != ui.Bottom.IsVisible || ui.TransportShade.IsHitTestVisible)
            throw new InvalidOperationException("The transport gradient was left behind or intercepted input.");
        if (stage == Stage.Transport) TransportTests.CheckTransportGroups(ui);
        int active = 0, drawn = 0;
        bool outputText = false, decoderText = false;
        Visit(player);
        Visit(ui);
        if (ui.Drawer.IsVisible != (stage == Stage.Diagnostics) || (stage != Stage.Diagnostics && ui.DrawerItems.Children.Count != 0) ||
            (stage == Stage.Diagnostics && (!outputText || !decoderText)) ||
            (stage == Stage.Transport && (!ui.TopBar.IsVisible || !ui.Bottom.IsVisible)) ||
            (stage == Stage.Hidden ? active != 0 : active == 0 || drawn == 0))
            throw new InvalidOperationException($"Unexpected HUD at {stage}: {active} connected, {drawn} visible finishes.");

        void Visit(Visual visual)
        {
            if (VisualTreeHelper.GetEffect(visual) is { } effect)
                throw new InvalidOperationException($"Unexpected {effect.GetType().Name} in the playback visual tree.");
            VectorBrush(VisualTreeHelper.GetOpacityMask(visual));
            // HwndHost overrides GetDrawing to synthesize a bitmap of its native child.
            // Inspect effects and masks on the host, but never request that bitmap.
            if (visual is HwndHost && !ReferenceEquals(visual, host))
                throw new InvalidOperationException($"Unexpected native host at {NodePath(visual)}.");
            var drawing = ReferenceEquals(visual, host) ? null : VisualTreeHelper.GetDrawing(visual);
            if (drawing != null) InspectDrawing(drawing, visual);
            if (visual is LiquidGlass glass)
            {
                if (glass.IsAncestorOf(ui.Timeline))
                    throw new InvalidOperationException("The seek rail is enclosed in a glass panel.");
                if (glass.IsRefracting || glass.IsConnected != glass.IsVisible)
                    throw new InvalidOperationException($"A {glass.Kind} surface is refracting or still connected while hidden.");
                if (glass.IsConnected) active++;
            }
            if (visual is GlassFinish finish)
            {
                if (finish.IsVisible && drawing is { Children.Count: > 0 }) drawn++;
                if (!finish.IsVisible && VisualTreeHelper.GetParent(finish) is Panel material &&
                    (material.RenderTransform.HasAnimatedProperties || material.Children.Cast<UIElement>().Any(c => c.HasAnimatedProperties)))
                    throw new InvalidOperationException("Hidden glass retained an active light or deformation.");
            }
            if (visual is TextBlock { IsVisible: true } text)
            {
                outputText |= text.Text == info.OutputColor;
                decoderText |= text.Text.Contains(info.Decoder) && text.Text.Contains(info.Renderer);
            }
            // Inspect hidden surfaces too. They may still hold brushes after the drawer was closed.
            if (visual is Panel panel) VectorBrush(panel.Background);
            if (visual is Border border) { VectorBrush(border.Background); VectorBrush(border.BorderBrush); }
            if (visual is Control control) { VectorBrush(control.Background); VectorBrush(control.BorderBrush); }
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
                Visit((Visual)VisualTreeHelper.GetChild(visual, i));
        }
    }

    private static string NodePath(Visual visual)
    {
        var segments = new Stack<string>();
        for (DependencyObject? node = visual; node != null; node = VisualTreeHelper.GetParent(node))
        {
            string name = node is FrameworkElement { Name.Length: > 0 } element ? "#" + element.Name : "";
            segments.Push(node.GetType().Name + name);
        }
        return string.Join(" / ", segments);
    }

    private static void InspectDrawing(Drawing drawing, Visual owner)
    {
        switch (drawing)
        {
            case DrawingGroup group:
                VectorBrush(group.OpacityMask);
                foreach (var child in group.Children) InspectDrawing(child, owner);
                break;
            case GeometryDrawing geometry:
                VectorBrush(geometry.Brush);
                VectorBrush(geometry.Pen?.Brush);
                break;
            case GlyphRunDrawing glyph:
                VectorBrush(glyph.ForegroundBrush);
                break;
            case ImageDrawing image:
                var source = image.ImageSource;
                throw new InvalidOperationException($"Unexpected ImageDrawing at {NodePath(owner)} · " +
                    $"{source?.GetType().Name} {source?.Width:F1} × {source?.Height:F1} DIP · " +
                    $"rect {image.Rect.Width:F1} × {image.Rect.Height:F1} · visible {(owner as UIElement)?.IsVisible}.");
            default:
                throw new InvalidOperationException($"Unexpected {drawing.GetType().Name} at {NodePath(owner)}.");
        }
    }

    private static void VectorBrush(Brush? brush)
    {
        if (brush != null && brush is not (SolidColorBrush or GradientBrush))
            throw new InvalidOperationException($"Unexpected {brush.GetType().Name} inside the playback overlay.");
    }

    // No rendering subscription here. Subscribing would wake the compositor that we are
    // measuring. A forgotten repeating animation clock used to post over 100 operations/s.
    private static async Task CheckIdleAsync(PlayerOverlay ui)
    {
        var hooks = ui.Dispatcher.Hooks;
        int renders = 0;
        double position = ui.Timeline.Value;
        void Count(object? sender, DispatcherHookEventArgs args)
        {
            if (args.Operation.Priority == DispatcherPriority.Render) renders++;
        }
        hooks.OperationCompleted += Count;
        try { await Task.Delay(1000); }
        finally { hooks.OperationCompleted -= Count; }
        Console.WriteLine($"  Hidden HUD · WPF Render priority callbacks over 1 s: {renders}.");
        if (ui.Bottom.IsVisible || ui.Timeline.Value != position || renders > 12)
            throw new InvalidOperationException("The hidden HUD kept updating its slider or running animations.");
    }

    // Keep the production controls and danmaku active simultaneously. Send only
    // window-local coordinates to the handlers. The desktop pointer never moves.
    private static MouseEventArgs Pointer(RoutedEvent evt) =>
        new(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = evt };

    private static async Task ExerciseTransportAsync(PlayerWindow player, PlayerOverlay ui, bool comments, bool paced)
    {
        var clock = Stopwatch.StartNew();
        int lightFrames = 0, previewFrames = 0;
        bool overGroup = true;
        var group = ui.PlaybackGroup;
        var material = (Grid)VisualTreeHelper.GetChild(group, 0);
        var light = (Border)material.Children[^1];
        Point? previousLight = null;
        double previousPreview = double.NaN;
        void Move()
        {
            double time = clock.Elapsed.TotalSeconds;
            double x = .5 + .48 * Math.Sin(time * 3.8);
            // Real PreviewMouseMove reads the desktop pointer, which is always
            // outside an offscreen window. Invoke the same two handlers with
            // one local sample, never a spurious leave followed by a move.
            player.Reveal();
            if (overGroup)
            {
                ui.PanelLight.Track(group.TranslatePoint(new Point(x * group.ActualWidth, .4 * group.ActualHeight), ui.PanelLight));
                if (group.IsConnected && group.IsVisible && light.Background is RadialGradientBrush beam &&
                    previousLight != beam.Center)
                {
                    previousLight = beam.Center;
                    lightFrames++;
                }
            }
            else
            {
                ui.PanelLight.Track(ui.Timeline.TranslatePoint(
                    new Point(x * ui.Timeline.ActualWidth, .5 * ui.Timeline.ActualHeight), ui.PanelLight));
                ui.Timeline.MoveTo(x * ui.Timeline.ActualWidth);
                if (ui.SeekTip.IsVisible && previousPreview != ui.PreviewShift.X)
                {
                    previousPreview = ui.PreviewShift.X;
                    previewFrames++;
                }
            }
        }
        // WPF can raise Rendering multiple times for a single composited frame.
        // An unguarded callback that changes layout would drive itself in a loop.
        TimeSpan? previousFrame = null;
        void OnFrame(object? sender, EventArgs args)
        {
            if (args is not RenderingEventArgs frame || frame.RenderingTime == previousFrame) return;
            previousFrame = frame.RenderingTime;
            Move();
        }
        using var lifetime = new CancellationTokenSource();
        var token = lifetime.Token;
        var dispatcher = ui.Dispatcher;
        async Task FeedAsync()
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(8));
                while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                    await dispatcher.InvokeAsync(Move, DispatcherPriority.Input, token).Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
        var producer = paced ? Task.Run(FeedAsync) : Task.CompletedTask;
        if (!paced) CompositionTarget.Rendering += OnFrame;
        try
        {
            string suffix = comments ? " + danmaku" : "";
            await MeasureAsync(player, ui, "Moving light" + suffix, 3, comments);
            ui.PanelLight.Extinguish();
            overGroup = false;
            await MeasureAsync(player, ui, "Timeline preview" + suffix, 3, comments);
        }
        finally
        {
            if (!paced) CompositionTarget.Rendering -= OnFrame;
            lifetime.Cancel();
            await producer;
            ui.Timeline.RaiseEvent(Pointer(Mouse.MouseLeaveEvent));
            ui.PanelLight.Extinguish();
        }
        Console.WriteLine($"  Control samples · glass {lightFrames}, timeline {previewFrames}.");
        bool adaptive = !SystemParameters.HighContrast && !SystemParameters.IsRemoteSession &&
            SystemParameters.ClientAreaAnimation && RenderCapability.Tier >> 16 >= 2 &&
            RenderCapability.IsPixelShaderVersionSupported(2, 0);
        if ((adaptive && lightFrames < 24) || previewFrames < 24 || ui.SeekTip.IsVisible || !ui.Bottom.IsVisible)
            throw new InvalidOperationException("The active controls or timeline preview were not exercised.");
    }

    private static async Task MeasureAsync(PlayerWindow player, PlayerOverlay ui, string label, double seconds, bool comments)
    {
        const double mib = 1024 * 1024;
        using var process = Process.GetCurrentProcess();
        var initial = player.State;
        var cpu = process.TotalProcessorTime;
        var timer = Stopwatch.StartNew();
        var delays = new List<double>();
        var visible = new List<int>();
        int independent = 0;
        var dispatcher = ui.Dispatcher;
        await Task.Run(async () =>
        {
            while (timer.Elapsed.TotalSeconds < seconds)
            {
                await Task.Delay(50).ConfigureAwait(false);
                long sent = Stopwatch.GetTimestamp();
                await dispatcher.InvokeAsync(() =>
                {
                    delays.Add(Stopwatch.GetElapsedTime(sent).TotalMilliseconds);
                    visible.Add(ui.Danmaku.DisplayedCount);
                    if (ui.Danmaku.Independent) independent++;
                    CheckPlayback(initial, player.State);
                }, DispatcherPriority.Input);
            }
        });
        var current = player.State;
        double elapsed = timer.Elapsed.TotalSeconds;
        process.Refresh();
        double load = (process.TotalProcessorTime - cpu).TotalSeconds / elapsed / Environment.ProcessorCount;
        long dropped = current.Diagnostics.DroppedFrames - initial.Diagnostics.DroppedFrames;
        double advance = current.Position - initial.Position;
        delays.Sort();
        Console.WriteLine($"  {label} · media {advance:F2}/{elapsed:F2}s · drops +{dropped} · CPU {load:P2} · " +
            $"working set {process.WorkingSet64 / mib:F1} MiB · input queue p95 {delays[(int)(delays.Count * .95)]:F2} ms " +
            $"max {delays[^1]:F2} ms · visible {visible.Min()}–{visible.Max()}" +
            (comments ? $" · DirectComposition samples {independent}/{visible.Count}." : "."));
        if (!current.Loaded || current.Paused || current.Buffering || Math.Abs(advance - elapsed) > .55 ||
            (comments ? visible.Min() < 10 : visible.Max() != 0))
            throw new InvalidOperationException("The measured playback interval was interrupted or missing its expected content.");
    }
}
