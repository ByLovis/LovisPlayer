using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Windows;
using System.Windows.Controls;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

/// <summary>One PQ video via disk, throttled loopback HTTP and a local Emby fixture.</summary>
internal static class PlaybackTelemetryTests
{
    internal static async Task RunAsync()
    {
        CheckRates();
        DanmakuBadgeTests.Check();
        var profile = Directory.CreateTempSubdirectory("LovisPlayer-telemetry-");
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "Assets", "HDR10.mp4");
            foreach (var local in new[] { path, new Uri(path).AbsoluteUri, @"\\?\" + path })
                if (await MediaSession.IsRemoteAsync(local, default)) throw new InvalidOperationException("Incorrect local file classification.");
            foreach (string share in new[] { @"\\server\media\clip", @"\\?\UNC\server\media\clip", "file://server/media/clip" })
                if (!await MediaSession.IsRemoteAsync(share, default)) throw new InvalidOperationException("Incorrect UNC share classification.");
            byte[] sample = await File.ReadAllBytesAsync(path);
            var fixture = new Fixture(sample);
            string tagged = Path.Combine(profile.FullName, "marked-input.mp4");
            await File.WriteAllBytesAsync(tagged, WithSyntheticProfile(sample));
            using var app = new PlayerServices(profile.FullName, new HttpClient(fixture));
            app.Settings.Player.Mute = true;
            app.Settings.ReportProgress = app.Settings.KeepHistory = app.Settings.Danmaku.Enabled = false;
            await using var relay = new MediaRelay(app.Http);
            string stream = relay.Register(new WebMedia(new Uri("http://127.0.0.1/fixture.mp4")));
            fixture.Video = stream;
            var server = new LibrarySource
            {
                Kind = SourceKind.Emby,
                Address = new Uri(new Uri(stream), "/emby/").AbsoluteUri,
                ServerId = "test",
                UserId = "viewer",
                Secret = "local"
            };
            var emby = PlayItem.FromEmby(server, new MediaItem { Id = "sample" }) with { IsTest = true };
            await CheckPlaybackAsync(app, fixture, new("本地影片", path) { IsTest = true }, new("网络影片", stream) { IsTest = true },
                new("配置记录测试", tagged) { IsTest = true }, emby);
            Console.WriteLine("PASS  HDR badge lifetime, no repeat after seek, local/HTTP buffering and synthetic Dolby Vision profile detection.");
        }
        finally { profile.Delete(recursive: true); }
    }

    // This is a fixture for the bundled silent single-track MP4 only. Insert a synthetic
    // Dolby Vision profile 8 configuration after hvcC. PQ samples remain byte-for-byte
    // identical. No RPU, hardware output or dynamic-metadata behavior is tested here.
    // Configuration layout: https://github.com/FFmpeg/FFmpeg/blob/master/libavformat/dovi_isom.c
    private static byte[] WithSyntheticProfile(byte[] movie)
    {
        static int Locate(ReadOnlySpan<byte> file, ReadOnlySpan<byte> tag)
        {
            int at = file.IndexOf(tag);
            if (at < 4 || file.LastIndexOf(tag) != at) throw new InvalidDataException("The bundled MP4 layout changed.");
            return at - 4;
        }

        const int size = 32;
        int sampleEntry = Locate(movie, "hvc1"u8);
        int insert = sampleEntry + BinaryPrimitives.ReadInt32BigEndian(movie.AsSpan(sampleEntry));
        int offsets = Locate(movie, "stco"u8);
        int data = Locate(movie, "mdat"u8);
        if (insert <= sampleEntry || insert >= offsets || offsets >= data ||
            BinaryPrimitives.ReadInt32BigEndian(movie.AsSpan(offsets + 12)) != 1 ||
            BinaryPrimitives.ReadInt32BigEndian(movie.AsSpan(offsets + 16)) != data + 8)
            throw new InvalidDataException("Expected a single video chunk after the fast-start MP4 index.");
        byte[] output = new byte[movie.Length + size];
        movie.AsSpan(0, insert).CopyTo(output);
        ReadOnlySpan<byte> config = [0, 0, 0, size, (byte)'d', (byte)'v', (byte)'v', (byte)'C', 1, 0, 16, 53, 16];
        config.CopyTo(output.AsSpan(insert));
        movie.AsSpan(insert).CopyTo(output.AsSpan(insert + size));
        foreach (int start in new[] { Locate(movie, "moov"u8), Locate(movie, "trak"u8), Locate(movie, "mdia"u8),
            Locate(movie, "minf"u8), Locate(movie, "stbl"u8), Locate(movie, "stsd"u8), sampleEntry })
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(movie.AsSpan(start));
            if (start >= insert || start + length < insert || start + length > data)
                throw new InvalidDataException("Unexpected MP4 video sample entry.");
            BinaryPrimitives.WriteInt32BigEndian(output.AsSpan(start), length + size);
        }
        BinaryPrimitives.WriteInt32BigEndian(output.AsSpan(offsets + size + 16), data + size + 8);
        return output;
    }

    private static void CheckRates()
    {
        var meter = new MediaDownloadRate(20);
        if (meter.Sample(20.1, 10, 9000) != null || meter.Sample(20.5, 512, 9000) != 1024 ||
            meter.Sample(21, 2048, 9000) != 2048 || meter.Sample(21.5, 2048, null) != 1536 ||
            meter.Sample(22, 2048, null) != 0 || meter.Sample(22.5, 1, null) != null ||
            meter.Sample(23, 513, null) != 1024 || meter.Sample(24, null, 4096) != 4096 ||
            meter.Sample(25, null, null) != null)
            throw new InvalidOperationException("Relay, stalled, restarted or direct media rates are wrong.");
    }

    private static async Task CheckPlaybackAsync(PlayerServices app, Fixture fixture, PlayItem local, PlayItem remote, PlayItem tagged, PlayItem emby)
    {
        var player = new PlayerWindow(app, [local, remote, tagged, emby], 0)
        {
            Width = 1280,
            Height = 720,
            Left = -20000,
            Top = -20000,
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.Closed += (_, _) => closed.TrySetResult();
        player.Show();
        try
        {
            var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
            async Task WaitForAsync(Func<bool> condition, string message)
            {
                var elapsed = Stopwatch.StartNew();
                while (!condition())
                {
                    if (ui.ErrorButtons.IsVisible) throw new InvalidOperationException(ui.StatusText.Text);
                    if (elapsed.Elapsed.TotalSeconds > 15 || closed.Task.IsCompleted) throw new TimeoutException(message);
                    await Task.Delay(30);
                }
            }
            bool LocalBufferHidden() => ui.Buffered.Visibility == Visibility.Collapsed && ui.Buffered.Width == 0 &&
                !ui.NetworkSpeed.IsVisible && ui.NetworkSpeed.Text.Length == 0;
            bool Downloading() => ui.NetworkSpeed.IsVisible && ui.NetworkSpeed.Text.Contains("KB/s");
            Rect Bounds(FrameworkElement element) => new(element.TranslatePoint(default, ui), element.RenderSize);
            Rect VerifyLabel()
            {
                ui.UpdateLayout();
                var label = Bounds(ui.NetworkBadge);
                if (!ui.NetworkBadge.IsVisible || ui.NetworkSpeed.Text.Length == 0 || ui.NetworkSpeed.Text.Contains("网速") ||
                    !Labels(ui.NetworkBadge).SequenceEqual([ui.NetworkSpeed.Text]) ||
                    ui.NetworkBadge.IsHitTestVisible || label.X is < 15 or > 25 || label.Y is < 47 or > 69 ||
                    label.Width is < 71 or > 73 || label.Height is < 20 or > 23 ||
                    ui.GoBack.IsVisible && (Math.Abs(label.X - Bounds(ui.GoBack).X) > 1 ||
                        label.Top - Bounds(ui.GoBack).Bottom is < 3 or > 13) ||
                    new FrameworkElement[] { ui.GoBack, ui.NameLabel, ui.Drawer, ui.WindowActions, ui.BadgeSlot, ui.Skip, ui.Message }
                        .Any(other => other.IsVisible && label.IntersectsWith(Bounds(other))) ||
                    ui.Danmaku.Clip == null || ui.Danmaku.Clip.FillContains(new Point(label.Left + 20, label.Top + 10)))
                    throw new InvalidOperationException($"Upper-left speed, window actions, drawer or danmaku exclusion is wrong at {ui.ActualWidth:F0}.");
                foreach (var x in new[] { label.Left + .75, label.Right - .75 })
                    foreach (var y in new[] { label.Top + .75, label.Bottom - .75 })
                        if (!ui.Danmaku.Clip.FillContains(new Point(x, y)))
                            throw new InvalidOperationException("The speed badge removed comments outside a rounded corner.");
                return label;
            }
            void VerifyHidden()
            {
                ui.UpdateLayout();
                if (ui.Bottom.IsVisible || ui.TopBar.IsVisible || ui.Drawer.IsVisible ||
                    ui.NetworkBadge.Visibility != Visibility.Collapsed || ui.NetworkSpeed.Text.Length != 0 ||
                    ui.Danmaku.Clip != null || ui.BadgeSlot.Margin.Left != ui.NetworkBadge.Margin.Left ||
                    ui.Message.Margin.Left != ui.NetworkBadge.Margin.Left)
                    throw new InvalidOperationException("The hidden speed badge retained text, a layout slot or a comment exclusion.");
            }
            bool NetworkTrackVisible() => ui.Buffered.IsVisible && ui.Buffered.Width > 0 &&
                ui.Buffered.Width <= ui.Timeline.ActualWidth - 12 + .1;
            static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            await WaitForAsync(() => ui.FormatBadges.IsVisible, "Local HDR badge did not appear.");
            var shown = Stopwatch.StartNew();
            var badges = Labels(ui.FormatBadges).ToArray();
            if (!badges.Contains("片源") || !badges.Contains("HDR") || ui.FormatBadges.IsHitTestVisible || !LocalBufferHidden())
                throw new InvalidOperationException("Local format or buffering overlay is incorrect.");
            CheckTransportLabels(ui);
            Click(ui.Stats);
            var localInfo = Labels(ui.DrawerItems).ToArray();
            if (!localInfo.Contains("片源格式") || localInfo.Any(t => t.Contains("缓冲") || t.Contains("预读") || t.Contains("网速")))
                throw new InvalidOperationException("Local diagnostics showed network cache data or missed the input format.");
            Click(ui.CloseDrawer);
            await WaitForAsync(() => !ui.FormatBadges.IsVisible, "The local badge remained on screen.");
            if (shown.Elapsed.TotalSeconds is < 2.65 or > 4.2)
                throw new InvalidOperationException($"Format badges were visible for {shown.Elapsed.TotalSeconds:0.00} seconds.");
            ui.Timeline.Value = 7;
            await WaitForAsync(() => ui.Timeline.Value > 7.3, "The local seek did not settle.");
            if (ui.FormatBadges.IsVisible || !LocalBufferHidden()) throw new InvalidOperationException("Seek replayed startup UI.");

            Click(ui.Next);
            await WaitForAsync(() => ui.FormatBadges.IsVisible && NetworkTrackVisible(), "Missing HTTP badge or prefetch track.");
            CheckTransportLabels(ui);
            Click(ui.Stats);
            var remoteInfo = Labels(ui.DrawerItems).ToArray();
            VerifyLabel();
            if (!remoteInfo.Contains("缓冲进度") || !remoteInfo.Contains("预读数据") ||
                !remoteInfo.Contains("网速") || !remoteInfo.Any(t => t.Contains('%')))
                throw new InvalidOperationException("Missing buffer progress in HTTP diagnostics.");
            await WaitForAsync(() => ui.Status.IsVisible && ui.StatusText.Text.StartsWith("缓冲中", StringComparison.Ordinal) &&
                ui.StatusText.Text.Contains('%') && !ui.Spinner.IsIndeterminate && ui.Spinner.Value < 100,
                "The paused HTTP stream did not show progress towards resuming.");
            var corner = VerifyLabel();
            Click(ui.CloseDrawer);
            ui.Bottom.Visibility = ui.TopBar.Visibility = Visibility.Collapsed;
            await Task.Delay(360);
            VerifyHidden();
            if (ui.StatusText.Text.Contains("网速") || !ui.Status.IsVisible)
                throw new InvalidOperationException("Hiding the controls changed the buffering prompt.");
            await Program.CaptureAsync(ui, "network-stall", 0);
            double stalled = player.State.Position;
            fixture.Resume.TrySetResult();
            await WaitForAsync(() => !ui.Status.IsVisible && player.State.Position > stalled + .25 &&
                player.State.Cache.BytesPerSecond >= 1024, "HTTP playback did not resume with an active transfer.");
            await Task.Delay(240); // Let the player sample the resumed transfer with the HUD hidden.
            VerifyHidden();
            player.Reveal();
            if (corner != VerifyLabel() || !Downloading())
                throw new InvalidOperationException("The first visible frame did not restore the latest HTTP rate.");
            Click(ui.Stats);
            await WaitForAsync(NetworkTrackVisible, "The HTTP prefetch track did not return after reveal.");
            VerifyLabel();
            Console.WriteLine($"  Direct HTTP active · {ui.NetworkSpeed.Text}");
            await Program.CaptureAsync(ui, "network-http", 0);
            await WaitForAsync(() => ui.NetworkSpeed.Text == "0 B/s", "HTTP EOF did not return to 0 B/s.");
            Click(ui.CloseDrawer);
            player.Width = 880;
            await WaitForAsync(() => ui.ActualWidth is > 0 and < 1000 && NetworkTrackVisible(),
                "Compact transport did not keep the prefetch track inside the timeline.");
            CheckTransportLabels(ui);
            VerifyLabel();
            Click(ui.Previous);
            await WaitForAsync(() => ui.NameLabel.Text == local.Title && ui.FormatBadges.IsVisible && LocalBufferHidden(),
                "HTTP prefetch data leaked into the next local file.");
            Click(ui.Next);
            Click(ui.Next);
            await WaitForAsync(() => ui.NameLabel.Text == tagged.Title && ui.FormatBadges.IsVisible &&
                Labels(ui.FormatBadges).Contains("Dolby Vision"), "No badge for the synthetic profile 8 configuration.");
            if (Labels(ui.FormatBadges).Contains("HDR") || !LocalBufferHidden())
                throw new InvalidOperationException("The profile 8 input showed conflicting or stale indicators.");
            Click(ui.Stats);
            if (!Labels(ui.DrawerItems).Any(s => s.Contains("Dolby Vision")))
                throw new InvalidOperationException("The input format disagreed with diagnostics.");
            Click(ui.CloseDrawer);
            player.Width = 1280;
            Click(ui.Next);
            await WaitForAsync(() => ui.FormatBadges.IsVisible && NetworkTrackVisible(), "Emby fixture playback failed.");
            Click(ui.Stats);
            await WaitForAsync(() => Downloading() && Labels(ui.DrawerItems).Contains(ui.NetworkSpeed.Text) &&
                Labels(ui.DrawerItems).Contains("接收数据"), "Emby transfer did not reach the HUD and information drawer.");
            await Task.Delay(1250);
            VerifyLabel();
            if (!Downloading()) throw new InvalidOperationException("The active Emby rate disappeared while data arrived.");
            Console.WriteLine($"  Emby relay active · {ui.NetworkSpeed.Text}");
            await Program.CaptureAsync(ui, "network-emby", 0);
            await WaitForAsync(() => ui.NetworkSpeed.Text == "0 B/s" && Labels(ui.DrawerItems).Contains("0 B/s"),
                "Emby retained a stale speed after the last byte.");
            Click(ui.CloseDrawer);
            var fixedPosition = VerifyLabel();
            var fixedReadout = Bounds(ui.NetworkSpeed);
            foreach (var value in new[] { "1 B/s", "1023.9 KB/s", "1023.9 MB/s", "128.25 GB/s" })
            {
                ui.SetNetworkSpeed(value);
                var actual = VerifyLabel();
                var readout = Bounds(ui.NetworkSpeed);
                // Measure the same glyphs without constraints. DesiredSize in a fixed
                // slot can mask text clipping, especially with display font rounding.
                ui.NetworkSpeed.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double natural = ui.NetworkSpeed.DesiredSize.Width;
                ui.NetworkSpeed.InvalidateMeasure();
                ui.UpdateLayout();
                if (actual != fixedPosition || fixedReadout != readout || natural > readout.Width + .1)
                    throw new InvalidOperationException($"Speed '{value}' needs {natural:F2} DIP in {readout} (was {fixedReadout}).");
            }
            ui.SetNetworkSpeed("0 B/s");
            // Exercise the actual idle timer while a network video is playing.
            player.Reveal();
            await WaitForAsync(() => !ui.Bottom.IsVisible, "The transport failed to auto-hide during Emby playback.");
            VerifyHidden();
            await Task.Delay(300);
            VerifyHidden();
            await Program.CaptureAsync(ui, "network-idle", 0);
            player.Reveal();
            if (fixedPosition != VerifyLabel() || ui.NetworkSpeed.Text != "0 B/s")
                throw new InvalidOperationException("The Emby rate did not return with the controls.");
            await WaitForAsync(NetworkTrackVisible, "The Emby prefetch track did not return after reveal.");
            await Program.CaptureAsync(ui, "network-revealed", 0);
            await DanmakuBadgeTests.CaptureCrossingAsync(ui, app.Settings.Danmaku);
            foreach (var (width, height) in new[] { (600, 500), (520, 372), (438, 275), (352, 214) })
            {
                player.Width = width;
                player.Height = height;
                await WaitForAsync(() => Math.Abs(ui.ActualWidth - width) < 1.5 && Math.Abs(ui.ActualHeight - height) < 1.5,
                    "Could not check the compact top bar.");
                var compact = VerifyLabel();
                Click(ui.OptionsButton);
                await Task.Delay(250);
                if (compact != VerifyLabel() || !ui.CloseDrawer.IsVisible || !ui.Timeline.IsVisible ||
                    height >= 360 && (!ui.Exit.IsVisible || !ui.GoBack.IsVisible))
                    throw new InvalidOperationException("The floating drawer hid controls or moved the speed.");
                await Program.CaptureAsync(ui, $"network-drawer-{width}", 0);
                Click(ui.CloseDrawer);
                if (compact != VerifyLabel()) throw new InvalidOperationException("The corner changed on close.");
            }
            Console.WriteLine("PASS  HUD speed follows idle/reveal, hidden HTTP recovery, Emby, EOF, compact titles and local reset.");
        }
        finally
        {
            fixture.Resume.TrySetResult();
            if (!closed.Task.IsCompleted) player.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    internal static void CheckTransportLabels(PlayerOverlay ui)
    {
        if (ui.Position.Text.Contains('%') || Labels(ui.Bottom).Any(text =>
            text.Contains("缓冲") || text.Contains("预读")))
            throw new InvalidOperationException("The transport displayed persistent network buffer text.");
    }

    private static IEnumerable<string> Labels(DependencyObject parent)
    {
        if (parent is TextBlock text) yield return text.Text;
        else
            foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
                foreach (string value in Labels(child)) yield return value;
    }

    private sealed class Fixture(byte[] movie) : HttpMessageHandler
    {
        public string Video { get; set; } = "";
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            static Task<HttpResponseMessage> Json(object data) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = JsonContent.Create(data) });
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/emby/System/Info/Public": return Json(new { Id = "test" });
                case "/emby/Users/viewer/Items/sample":
                    return Json(new { Id = "sample", Name = "网络影片 · Emby", Type = "Movie" });
                case "/emby/Items/sample/PlaybackInfo":
                    return Json(new
                    {
                        PlaySessionId = "local",
                        MediaSources = new[] { new { Id = "source", Container = "mp4", DirectStreamUrl = Video } }
                    });
                case "/fixture.mp4": break;
                default: throw new InvalidOperationException("Unexpected telemetry request.");
            }
            var range = request.Headers.Range?.Ranges.FirstOrDefault();
            int start = (int)(range?.From ?? 0), end = (int)Math.Min(range?.To ?? movie.Length - 1, movie.Length - 1);
            if (start > end) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable));
            var response = new HttpResponseMessage(range == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new StreamContent(new GatedStream(movie, start, end - start + 1, Resume.Task))
            };
            if (range != null) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, movie.Length);
            response.Content.Headers.ContentType = new("video/mp4");
            response.Headers.AcceptRanges.Add("bytes");
            return Task.FromResult(response);
        }
    }

    // The fast-start MP4 stores its index first. Supply enough frames for playback, then
    // hold the socket open until the test actually observes mpv's paused-for-cache state.
    private sealed class GatedStream(byte[] movie, int start, int count, Task resume) : MemoryStream(movie, start, count, false)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            const int boundary = 160 * 1024;
            if (Position >= boundary)
            {
                await resume.WaitAsync(cancellationToken);
                if (Position < Length)
                {
                    await Task.Delay(72, cancellationToken);
                    buffer = buffer[..Math.Min(8192, buffer.Length)];
                }
            }
            else buffer = buffer[..Math.Min(buffer.Length, boundary - (int)Position)];
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }
}
