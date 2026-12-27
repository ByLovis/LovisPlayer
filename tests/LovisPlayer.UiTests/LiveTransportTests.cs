using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

/// <summary>Explicit, authorized test account only. Use an original video stream, with no
/// progress reporting, profile reuse, comment matching, screenshots or media names in output.</summary>
internal static class LiveTransportTests
{
    internal static async Task RunAsync(string origin, Func<string> readSecret)
    {
        if (!origin.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Use HTTPS.");
        var root = Directory.CreateTempSubdirectory("LovisPlayer-live-transport-");
        try
        {
            using var app = new PlayerServices(root.FullName);
            var settings = app.Settings;
            settings.Player = new PlaybackOptions { Volume = 0, Mute = true, BufferMb = 16, Resume = false, Skip = SkipMode.Off };
            settings.ReportProgress = settings.KeepHistory = settings.Danmaku.Enabled = false;
            Console.WriteLine("Enter account, then password. Input is hidden.");
            var account = await EmbyClient.LoginAsync(app.Http, origin, readSecret(), readSecret(), settings.DeviceId);
            var client = new EmbyClient(app.Http, account, settings.DeviceId);
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
                var ct = timeout.Token;
                await client.VerifyServerAsync(ct);
                var movies = await client.ItemsAsync(new(Types: "Movie", Limit: 1), ct);
                var movie = await client.ItemAsync(movies.Items.First().Id, ct);
                var ticket = await client.PrepareAsync(movie, ct: ct);
                if (ticket.Transcoding) throw new InvalidDataException("Requires a direct stream.");
                await using var relay = new MediaRelay();
                var address = relay.Register(ticket.Media, ticket.Source.Container);
                await CheckAsync(app, relay, address, ct);
            }
            finally
            {
                await client.LogoutAsync();
                Console.WriteLine("Temporary session logged out.");
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task CheckAsync(PlayerServices app, MediaRelay relay, string address, CancellationToken ct)
    {
        var player = new PlayerWindow(app, [new("网络定位测试", address) { IsTest = true }], 0)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Width = 1260,
            Height = 740,
            Left = -26000,
            Top = -26000,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.Closed += (_, _) => closed.TrySetResult();
        player.Show();
        try
        {
            var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
            var seek = ui.Timeline;
            async Task UntilAsync(Func<bool> ready)
            {
                while (!ready())
                {
                    if (closed.Task.IsCompleted || ui.ErrorButtons.IsVisible || relay.BytesSent > (96L << 20))
                        throw new InvalidDataException("Live stream unavailable or transfer limit reached.");
                    await Task.Delay(25, ct);
                }
            }

            await UntilAsync(() => player.State is
            {
                Loaded: true, Started: true, Seekable: true,
                Position: > .35, Duration: > 90
            } && seek.IsEnabled && seek.ActualWidth > 300);
            ui.Toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => player.State.Paused && ui.Buffered.IsVisible && ui.Buffered.Width > 0);
            PlaybackTelemetryTests.CheckTransportLabels(ui);
            Console.WriteLine("Initial frame and network prefetch track without persistent buffer text confirmed.");
            long before = player.State.RestartCount;
            double target = Math.Floor(player.State.Duration * .37);
            double x = 6 + (seek.ActualWidth - 12) * target / seek.Maximum;
            bool reverted = false;
            seek.ValueChanged += (_, args) => reverted |= Math.Abs(args.NewValue - target) > 1;
            var elapsed = Stopwatch.StartNew();
            seek.BeginGesture(x);
            seek.EndGesture(x);
            await UntilAsync(() => player.State is { Paused: true, Seeking: false, Buffering: false } state &&
                state.RestartCount > before && Math.Abs(state.Position - target) < .6);
            long wait = elapsed.ElapsedMilliseconds;
            await Task.Delay(620, ct);
            if (reverted || Math.Abs(seek.Value - target) > .6 || !ui.Buffered.IsVisible)
                throw new InvalidOperationException("The visible clock did not follow the decoded clock.");
            Console.WriteLine($"PASS  Read-only Emby direct stream, 37% click, confirmed paused frame in {wait} ms, " +
                $"no snap-back, {relay.BytesSent / 1048576d:F1} MiB through relay.");
        }
        finally
        {
            if (!closed.Task.IsCompleted) player.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
    }
}
