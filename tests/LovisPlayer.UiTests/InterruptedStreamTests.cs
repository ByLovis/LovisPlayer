using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

/// <summary>libmpv can report an ordinary EOF after a dropped connection, even with most of a movie left.</summary>
internal static class InterruptedStreamTests
{
    internal static async Task RunAsync()
    {
        var directory = Directory.CreateTempSubdirectory("LovisPlayer-interruption-");
        try
        {
            string movie = Path.Combine(AppContext.BaseDirectory, "Assets", "HDR10.mp4");
            var server = new Fixture(await File.ReadAllBytesAsync(movie));
            using var app = new PlayerServices(directory.FullName, new HttpClient(server));
            // Metadata and progress stay in memory. Both the fixture and the player's real relay
            // expose only loopback sockets, so the decoder sees actual HTTP framing and truncation.
            await using var origin = new MediaRelay(app.Http);
            server.Stream = new Uri(origin.Register(new WebMedia(new Uri("http://127.0.0.1/fixture.mp4"))));
            var source = new LibrarySource
            {
                Kind = SourceKind.Emby,
                Address = new Uri(server.Stream, "/emby/").AbsoluteUri,
                ServerId = "fixture",
                UserId = "viewer",
                Secret = "loopback-fixture"
            };
            app.Settings.Sources.Add(source);
            app.Select(source);
            app.Settings.Player = new PlaybackOptions { AutoNext = true, Resume = true, Mute = true, Speed = 2 };
            app.Settings.Danmaku.Enabled = false;
            app.Settings.KeepHistory = app.Settings.ReportProgress = true;

            var first = PlayItem.FromEmby(source, new MediaItem { Id = "movie", Name = "断流测试", Type = "Movie" });
            await CheckPlayerAsync(app, server, first, PlayItem.Direct(movie));
            Console.WriteLine("PASS  Interrupted HTTP playback, partial Emby stop, no auto-advance, retry and resume.");
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task CheckPlayerAsync(PlayerServices app, Fixture server, PlayItem first, PlayItem next)
    {
        var player = new PlayerWindow(app, [first, next], 0)
        {
            Width = 960,
            Height = 580,
            Left = -20000,
            Top = -20000,
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowActivated = false,
            ShowInTaskbar = false
        };
        bool closed = false;
        player.Closed += (_, _) => closed = true;
        player.Show();
        try
        {
            var ui = player.OwnedWindows.OfType<PlayerOverlay>().Single();
            IdleVideoTests.AssertBlack(player);
            void CheckQueue()
            {
                if (closed || ui.NameLabel.Text == next.Title)
                    throw new InvalidOperationException("A truncated stream closed playback or advanced the queue.");
            }

            await UntilAsync(() =>
            {
                CheckQueue();
                return ui.Retry.IsVisible && ui.Retry.IsEnabled && !server.Stops.IsEmpty;
            }, "Expected a retry action and a stopped report after the stream broke.");
            IdleVideoTests.AssertBlack(player);

            var history = app.Settings.History.SingleOrDefault(h => h.Key == first.Key);
            var stop = server.Stops.Single();
            if (stop.Session != "interrupted" || history == null || history.Completed ||
                history.Resume < 3 || history.Resume >= history.Duration - 2 ||
                Math.Abs(stop.Position.TotalSeconds - history.Seconds) > .05)
                throw new InvalidOperationException("The incomplete position was not preserved in both Emby and history.");

            server.Restored = true;
            ui.Retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() =>
            {
                CheckQueue();
                if (ui.ErrorButtons.IsVisible) throw new InvalidOperationException("A healthy retry failed.");
                return ui.Timeline.Value > .2;
            }, "Retry never started.");
            if (ui.Timeline.Value < history.Resume - 1)
                throw new InvalidOperationException("Retry restarted the movie instead of resuming it.");
            await UntilAsync(() =>
            {
                CheckQueue();
                return ui.Timeline.Value > history.Resume + .5;
            }, "Playback stalled at the previous end of the stream.");
        }
        finally
        {
            if (!closed) player.Close();
            await UntilAsync(() => closed, "The interrupted player did not release its window.");
        }

        var stops = server.Stops.ToArray();
        if (stops.Length != 2 || stops[1].Session != "restored" || stops[1].Position <= stops[0].Position ||
            app.Settings.History.Single().Completed)
            throw new InvalidOperationException("Closing the resumed session did not save its own partial progress.");
    }

    private static async Task UntilAsync(Func<bool> predicate, string failure)
    {
        var timer = Stopwatch.StartNew();
        while (!predicate())
        {
            if (timer.Elapsed > TimeSpan.FromSeconds(24)) throw new TimeoutException(failure);
            await Task.Delay(40);
        }
    }

    private sealed class Fixture(byte[] movie) : HttpMessageHandler
    {
        public Uri Stream { get; set; } = null!;
        public volatile bool Restored;
        public ConcurrentQueue<(string Session, TimeSpan Position)> Stops { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/fixture.mp4":
                    return Video(request.Headers.Range?.Ranges.FirstOrDefault());
                case "/emby/System/Info/Public":
                    return Json(new { Id = "fixture" });
                case "/emby/Users/viewer/Items/movie":
                    // The server may not have committed the final report yet. Retry must use
                    // the decoder's last valid position even when this response is stale.
                    return Json(new
                    {
                        Id = "movie",
                        Name = "断流测试",
                        Type = "Movie",
                        UserData = new { PlaybackPositionTicks = 0 }
                    });
                case "/emby/Items/movie/PlaybackInfo":
                    return Json(new
                    {
                        PlaySessionId = Restored ? "restored" : "interrupted",
                        MediaSources = new[] { new { Id = "version", Container = "mp4", DirectStreamUrl = Stream.AbsoluteUri } }
                    });
                case "/emby/Sessions/Playing/Stopped":
                    using (var data = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
                    {
                        var body = data.RootElement;
                        Stops.Enqueue((body.GetProperty("PlaySessionId").GetString()!,
                            TimeSpan.FromTicks(body.GetProperty("PositionTicks").GetInt64())));
                    }
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                case "/emby/Sessions/Playing":
                case "/emby/Sessions/Playing/Progress":
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                default:
                    throw new InvalidOperationException("Unexpected request in the interrupted playback test.");
            }
        }

        private static HttpResponseMessage Json(object data) => new(HttpStatusCode.OK) { Content = JsonContent.Create(data) };

        private HttpResponseMessage Video(RangeItemHeaderValue? range)
        {
            // The bundled fast-start sample has its first eight seconds within the first 54%.
            // Advertise the whole requested range, then cut the body short and fail range retries.
            int available = Restored ? movie.Length : movie.Length * 54 / 100;
            int start = checked((int)(range?.From ?? 0));
            int end = (int)Math.Min(range?.To ?? long.MaxValue, movie.Length - 1L);
            if (start > end) return new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
            if (start >= available) return new HttpResponseMessage(HttpStatusCode.BadGateway);
            var response = new HttpResponseMessage(range == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(movie, start, Math.Min(end + 1, available) - start)
            };
            response.Headers.AcceptRanges.Add("bytes");
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
            response.Content.Headers.ContentLength = end - start + 1;
            if (range != null) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, movie.Length);
            return response;
        }
    }
}
