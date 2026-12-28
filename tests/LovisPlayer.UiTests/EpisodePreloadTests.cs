using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

/// <summary>Real mpv playback against a private loopback origin with separate byte counters for each episode.</summary>
internal static class EpisodePreloadTests
{
    private const int BufferMb = 32;
    private const int Budget = BufferMb * 1024 * 1024;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

    internal static async Task RunAsync()
    {
        var profile = Directory.CreateTempSubdirectory("LovisPlayer-preload-");
        try
        {
            var fixture = new Fixture(await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "HDR10.mp4")));
            using var app = new PlayerServices(profile.FullName, new HttpClient(fixture));
            await using var origin = new MediaRelay(app.Http);
            foreach (var episode in fixture.Episodes)
                episode.Url = origin.Register(new WebMedia(new Uri($"http://127.0.0.1/media/{episode.Item.Id}")), "mp4");
            var source = new LibrarySource
            {
                Kind = SourceKind.Emby,
                Address = new Uri(new Uri(fixture.Episodes[0].Url), "/emby/").AbsoluteUri,
                ServerId = "preload",
                UserId = "viewer",
                Secret = "loopback-fixture"
            };
            app.Settings.Sources.Add(source);
            app.Select(source);
            var first = fixture.Episodes[0].Item;
            app.Settings.RememberVersion(source, first, first.MediaSources![1]);
            Check(!app.Settings.Player.PreloadNextEpisode, "A new profile enabled speculative episode traffic.");
            app.Settings.Player.Mute = true;
            app.Settings.Player.AutoNext = true;
            app.Settings.Player.BufferMb = BufferMb;
            app.Settings.Danmaku.Enabled = false;
            app.Settings.KeepHistory = app.Settings.ReportProgress = true;

            var player = new PlayerWindow(app, [PlayItem.FromEmby(source, fixture.Episodes[0].Item)], 0)
            {
                Width = 960,
                Height = 580,
                Left = -22000,
                Top = -22000,
                WindowStartupLocation = WindowStartupLocation.Manual,
                ShowActivated = false,
                ShowInTaskbar = false
            };
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.Closed += (_, _) => closed.TrySetResult();
            player.Show();
            try { await ExerciseAsync(app, player, player.OwnedWindows.OfType<PlayerOverlay>().Single(), fixture); }
            finally
            {
                if (!closed.Task.IsCompleted) player.Close();
                await closed.Task.WaitAsync(Deadline);
            }

            await fixture.Episodes[^1].Cancelled.Task.WaitAsync(Deadline);
            var expected = fixture.Episodes.SkipLast(1).SelectMany(e => new[] { (e.Item.Id, "Start"), (e.Item.Id, "Stopped") });
            Check(fixture.Reports.Where(r => r.Kind != "Progress").SequenceEqual(expected) &&
                !fixture.Reports.Any(r => r.Id == fixture.Episodes[^1].Item.Id) &&
                !app.Settings.History.Any(h => h.ItemId == fixture.Episodes[^1].Item.Id),
                "Preloading changed Emby session order or saved progress for an unwatched episode.");
            Check(new SettingsStore(profile.FullName).Value.Player.PreloadNextEpisode,
                "The episode preload switch did not survive a settings round trip.");
            Console.WriteLine("PASS  Preload shutdown, isolated playback reports, watch history and saved switch.");
        }
        finally { profile.Delete(recursive: true); }
    }

    private static async Task ExerciseAsync(PlayerServices app, PlayerWindow player, PlayerOverlay ui, Fixture fixture)
    {
        var episodes = fixture.Episodes;
        async Task UntilAsync(Func<bool> ready, string failure)
        {
            var timer = Stopwatch.StartNew();
            while (!ready())
            {
                if (!player.IsVisible || ui.ErrorButtons.IsVisible || timer.Elapsed > Deadline)
                    throw new InvalidOperationException($"{failure} {ui.NameLabel.Text}, {player.State.Position:F2}s. {ui.StatusText.Text}");
                await Task.Delay(25);
            }
        }
        Task PlayingAsync(Episode episode) => UntilAsync(() => ui.NameLabel.Text == episode.Item.FullTitle &&
            ui.Timeline.IsEnabled && ui.Next.IsEnabled && player.State is { Started: true, Seeking: false, Position: > .15 } &&
            fixture.Reports.Contains((episode.Item.Id, "Start")), $"Could not play {episode.Item.Id}.");

        void Enable(bool value)
        {
            Click(ui.Queue);
            var toggle = ui.DrawerItems.Children.OfType<DockPanel>().SelectMany(p => p.Children.OfType<CheckBox>())
                .Single(c => AutomationProperties.GetName(c) == "预载下一集");
            Check(toggle.IsChecked == !value, "The queue switch disagreed with the active preload setting.");
            toggle.IsChecked = value;
            Check(app.Settings.Player.PreloadNextEpisode == value, "The queue switch did not update preload settings.");
            Click(ui.CloseDrawer);
        }

        async Task PreloadAsync(Episode next, Func<bool> observed)
        {
            Check(next.Requests.IsEmpty, $"The player read {next.Item.Id} before its predecessor reached 80%.");
            long current = player.State.LoadId;
            ui.Timeline.Value = player.State.Duration * .81;
            await UntilAsync(() => observed() || player.State.LoadId != current, $"No background read for {next.Item.Id}.");
            Check(player.State.LoadId == current && !fixture.Reports.Any(r => r.Id == next.Item.Id) &&
                !app.Settings.History.Any(h => h.ItemId == next.Item.Id),
                $"Preloading {next.Item.Id} started a new playback session.");
        }

        await PlayingAsync(episodes[0]);
        var second = episodes[1];
        double duration = player.State.Duration;
        ui.Timeline.Value = duration * .81;
        await UntilAsync(() => !player.State.Seeking && player.State.Position >= duration * .86,
            "Could not exercise the disabled switch above 80%.");
        Click(ui.Toggle);
        await UntilAsync(() => player.State.Paused, "Could not pause the first episode.");
        Check(second.Requests.IsEmpty, "The disabled switch fetched the next episode.");
        ui.Timeline.Value = duration * .65;
        await UntilAsync(() => !player.State.Seeking && Math.Abs(player.State.Position - duration * .65) < .12,
            "The rewind below the preload threshold did not settle.");
        Enable(true);

        // Preview past the threshold, then commit just below it. Only the decoded clock may trigger a transfer.
        double X(double fraction) => 6 + fraction * (ui.Timeline.ActualWidth - 12);
        ui.Timeline.BeginGesture(X(.94));
        await Task.Delay(360);
        Check(ui.Timeline.IsScrubbing && ui.Timeline.Value > duration * .9 && second.Requests.IsEmpty,
            "An uncommitted pointer position started a preload.");
        ui.Timeline.EndGesture(X(.785));
        await UntilAsync(() => !player.State.Seeking && Math.Abs(player.State.Position - duration * .785) < .12,
            "The below-threshold seek did not settle.");
        await Task.Delay(360);
        Check(player.State.Position < duration * .8 && second.Requests.IsEmpty, "Playback below 80% fetched the next episode.");

        long firstLoad = player.State.LoadId;
        Click(ui.Toggle);
        await UntilAsync(() => second.Bytes >= second.Size || player.State.LoadId != firstLoad,
            "Crossing 80% did not fetch the next episode.");
        Check(player.State.LoadId == firstLoad && player.State.Position >= duration * .8 &&
            episodes.Skip(2).All(e => e.Requests.IsEmpty) &&
            fixture.Reports.All(r => r.Id == episodes[0].Item.Id && r.Kind != "Stopped") &&
            !app.Settings.History.Any(h => h.ItemId == second.Item.Id),
            "The first preload ran too early, read further episodes or changed playback progress.");
        CheckPrefix(second);
        int requests = second.Requests.Count;
        await PlayingAsync(second); // Let the first episode reach natural EOF.
        Check(player.State.Position >= second.Item.Resume - .2, "The cached episode lost its Emby resume point.");
        Check(second.Requests.Count == requests && second.Bytes == second.Size &&
            app.Settings.History.Single(h => h.ItemId == episodes[0].Item.Id).Completed,
            "Auto-advance downloaded the cached episode again or lost the first episode's completion.");
        Console.WriteLine("PASS  Default off, preview and seeks below 80%, natural threshold crossing and cached resume.");

        var third = episodes[2];
        await PreloadAsync(third, () => third.Held.Task.IsCompleted);
        Enable(false);
        await UntilAsync(() => third.Cancelled.Task.IsCompleted, "Disabling preload left the upstream request open.");
        Check(second.Requests.Count == requests && third.Requests.Count == 1 &&
            ui.NameLabel.Text == second.Item.FullTitle, "Disabling preload restarted a transfer or changed episodes.");
        Click(ui.Next);
        await PlayingAsync(third);

        var fourth = episodes[3];
        Enable(true);
        await PreloadAsync(fourth, () => !fourth.Requests.IsEmpty);
        double position = player.State.Position;
        await UntilAsync(() => player.State.Position > position + .4, "The failed preload interrupted the playing episode.");
        Check(fourth.Requests.Count == 1 && fourth.Bytes == 0 && ui.NameLabel.Text == third.Item.FullTitle &&
            !ui.ErrorButtons.IsVisible, "A failed preload retried on every tick or replaced the active video.");
        fourth.Unavailable = false;
        Click(ui.Next);
        await PlayingAsync(fourth);

        var fifth = episodes[4];
        await PreloadAsync(fifth, () => fifth.Held.Task.IsCompleted);
        Click(ui.Next);
        await PlayingAsync(fifth);
        await UntilAsync(() => fifth.Cancelled.Task.IsCompleted, "An early next click leaked the stalled preload.");
        Console.WriteLine("PASS  Disabling or advancing cancels stalled requests and HTTP failure preserves playback.");

        foreach (var next in episodes[5..7])
        {
            await PreloadAsync(next, () => !next.Requests.IsEmpty);
            Click(ui.Toggle); // Let slow disks commit the prefix without racing the current video's EOF.
            Click(ui.Stats);
            await UntilAsync(() => player.State.Paused && ui.DrawerItems.Children.OfType<StackPanel>()
                .SelectMany(p => p.Children.OfType<TextBlock>()).Any(t => t.Text.StartsWith("已就绪", StringComparison.Ordinal)),
                "The partial preload never reported a committed prefix.");
            Click(ui.CloseDrawer);
            CheckPrefix(next);
            int before = next.Requests.Count;
            long prior = player.State.LoadId;
            var timer = Stopwatch.StartNew();
            Click(ui.Next);
            await UntilAsync(() => player.State is { Started: true, Paused: false, Seeking: false } state &&
                state.LoadId != prior, "The partially cached episode failed to start.");
            long elapsed = timer.ElapsedMilliseconds;
            string tailAtStart = next.Requests.Count == before ? "not requested" : next.TailReturned ? "received" : "pending";
            await PlayingAsync(next);
            // Episode 6 has only a trailing free box beyond the cache. mpv may skip its last byte.
            // Episode 7 needs the uncached part of the very first frame to start decoding.
            if (!next.DelayTail)
                await UntilAsync(() => next.Bytes >= next.Size, "The uncached video frames were not delivered.");
            var tails = next.Requests.Skip(before).ToArray();
            Check(tails.All(r => r?.From >= Budget) && (next.DelayTail || tails.FirstOrDefault()?.From == Budget),
                $"Opening {next.Item.Id} downloaded part of the cached prefix again.");
            Check(next.Bytes <= next.Size, $"Opening {next.Item.Id} transferred {next.Bytes} bytes for a {next.Size}-byte file.");
            Console.WriteLine($"  {next.Item.Id} · click to mpv start {elapsed} ms, suffix headers at startup={tailAtStart}, " +
                $"origin bytes={next.Bytes}/{next.Size}, suffix requests={tails.Length}.");
        }
        Console.WriteLine("PASS  32 MiB prefix limit, cached startup and decoding a frame split across the cache boundary.");

        var expired = episodes[7];
        await PreloadAsync(expired, () => expired.Bytes == Budget);
        Click(ui.Toggle);
        await UntilAsync(() => player.State.Paused, "Could not pause while the signed URL expired.");
        Click(ui.Next);
        await PlayingAsync(expired);
        Check(expired.Tickets == 2 && expired.Rejected,
            "An expired stream could not be reopened once with a fresh ticket.");
        Console.WriteLine("PASS  Expired preloaded URL recovered with a single new ticket.");
        var last = episodes[^1];
        await PreloadAsync(last, () => last.Held.Task.IsCompleted);
    }

    private static void CheckPrefix(Episode episode)
    {
        long offset = 0;
        foreach (var range in episode.Requests)
        {
            if (range is not { From: long start, To: long end } || start != offset || end >= Budget)
                throw new InvalidOperationException($"{episode.Item.Id} expected a bounded range at {offset}, got {range}.");
            offset = Math.Min(end + 1, episode.Size);
        }
        int expected = Math.Min(Budget, episode.Size);
        Check(offset == expected && episode.Bytes == expected,
            $"Expected {expected} preloaded bytes from a {episode.Size}-byte file, observed {episode.Bytes}.");
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
    }

    private sealed class Fixture(byte[] sample) : HttpMessageHandler
    {
        public Episode[] Episodes { get; } =
        [
            new(1, sample), new(2, sample, resume: 4), new(3, sample) { StallFirst = true },
            new(4, sample) { Unavailable = true }, new(5, sample) { StallFirst = true },
            new(6, Padded(sample)) { DelayTail = true }, new(7, SplitFirstFrame(sample)),
            new(8, SplitFirstFrame(sample)) { Expire = true }, new(9, sample) { StallFirst = true }
        ];
        public ConcurrentQueue<(string Id, string Kind)> Reports { get; } = new();

        private static byte[] Padded(byte[] sample)
        {
            // A trailing MP4 free box makes the file exactly one byte larger than the selected cache.
            var result = new byte[Budget + 1];
            sample.CopyTo(result, 0);
            var tail = result.AsSpan(sample.Length);
            BinaryPrimitives.WriteInt32BigEndian(tail, tail.Length);
            "free"u8.CopyTo(tail[4..]);
            return result;
        }

        private static byte[] SplitFirstFrame(byte[] sample)
        {
            // The bundled fast-start file has one chunk, with its first video packet larger than 32 KiB.
            // Move mdat after a free box and patch its only chunk offset. Preserve every frame byte.
            const int cached = 32 * 1024;
            int chunk = sample.AsSpan().IndexOf("stco"u8) - 4;
            int sizes = sample.AsSpan().IndexOf("stsz"u8) - 4;
            int media = sample.AsSpan().IndexOf("mdat"u8) - 4;
            if (chunk < 0 || sizes < 0 || media <= Math.Max(chunk, sizes) ||
                BinaryPrimitives.ReadInt32BigEndian(sample.AsSpan(chunk + 12)) != 1 ||
                BinaryPrimitives.ReadInt32BigEndian(sample.AsSpan(chunk + 16)) != media + 8 ||
                BinaryPrimitives.ReadInt32BigEndian(sample.AsSpan(sizes + 20)) <= cached)
                throw new InvalidDataException("Expected the bundled single-chunk fast-start MP4.");
            int gap = Budget - cached - (media + 8);
            byte[] result = new byte[sample.Length + gap];
            sample.AsSpan(0, media).CopyTo(result);
            BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(media), gap);
            "free"u8.CopyTo(result.AsSpan(media + 4));
            sample.AsSpan(media).CopyTo(result.AsSpan(media + gap));
            BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(chunk + 16), Budget - cached);
            return result;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
            Episode Lookup(string id) => Episodes.Single(e => e.Item.Id == id);
            string[] path = request.RequestUri!.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            switch (path)
            {
                case ["media", var clip]:
                    return await Lookup(clip).OpenAsync(request, ct);
                case ["emby", "System", "Info", "Public"]:
                    return Json(new { Id = "preload" });
                case ["emby", "Shows", "show", "Episodes"]:
                    return Json(new { Items = Episodes.Select(e => e.Item), TotalRecordCount = Episodes.Length });
                case ["emby", "Shows", "show", "Seasons"]:
                    return Json(new ItemPage());
                case ["emby", "Users", "viewer", "Items", var item]:
                    return Json(Lookup(item).Item);
                case ["emby", "Items", var id, "PlaybackInfo"]:
                    var episode = Lookup(id);
                    if (episode.Item.MediaSources is { Length: > 1 })
                    {
                        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                        Check(body.RootElement.GetProperty("MediaSourceId").GetString() == "source-" + id,
                            "Foreground playback or the next episode preload lost the remembered series version.");
                    }
                    Interlocked.Increment(ref episode.Tickets);
                    return Json(new
                    {
                        PlaySessionId = "session-" + id,
                        MediaSources = new[] { new { Id = "source-" + id, Container = "mp4", episode.Size,
                            SupportsDirectPlay = true, SupportsDirectStream = true, DirectStreamUrl = episode.Url } }
                    });
                case ["emby", "Sessions", "Playing"] or ["emby", "Sessions", "Playing", "Progress" or "Stopped"]:
                    using (var data = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
                        Reports.Enqueue((data.RootElement.GetProperty("ItemId").GetString()!, path.Length == 3 ? "Start" : path[3]));
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                default:
                    throw new InvalidOperationException("Unexpected preload fixture request.");
            }
        }
    }

    private sealed class Episode(int number, byte[] movie, int resume = 0)
    {
        public MediaItem Item { get; } = new()
        {
            Id = $"episode-{number}",
            Name = $"第 {number} 集",
            Type = "Episode",
            SeriesId = "show",
            SeriesName = "本地预载测试",
            SeasonId = "season",
            ParentIndexNumber = 1,
            IndexNumber = number,
            MediaSources = number > 2 ? null :
            [
                new() { Id = $"other-episode-{number}", Name = "其它版本" },
                new() { Id = $"source-episode-{number}", Name = "选定版本" }
            ],
            RunTimeTicks = TimeSpan.FromSeconds(16).Ticks,
            UserData = new() { PlaybackPositionTicks = TimeSpan.FromSeconds(resume).Ticks }
        };
        public string Url { get; set; } = "";
        public int Size => movie.Length;
        public bool StallFirst { get; init; }
        public bool DelayTail { get; init; }
        public volatile bool TailReturned;
        public int Tickets;
        public bool Expire { get; init; }
        public volatile bool Rejected;
        public volatile bool Unavailable;
        public TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<RangeItemHeaderValue?> Requests { get; } = new();
        private long _bytes;
        public long Bytes => Interlocked.Read(ref _bytes);

        public async Task<HttpResponseMessage> OpenAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var range = request.Headers.Range?.Ranges.SingleOrDefault();
            if (request.Method == HttpMethod.Get)
            {
                Requests.Enqueue(range);
                if (Expire && Tickets == 1 && Requests.Count > 1)
                {
                    Rejected = true;
                    return new HttpResponseMessage(HttpStatusCode.Gone);
                }
                if (StallFirst && Held.TrySetResult())
                {
                    // MediaRelay propagates the real client disconnect while upstream headers are pending.
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { Cancelled.TrySetResult(); throw; }
                }
                if (range?.From >= Budget)
                {
                    if (DelayTail) await Task.Delay(1200, ct);
                    TailReturned = true;
                }
            }
            if (Unavailable) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            int start = checked((int)(range?.From ?? 0));
            int end = (int)Math.Min(range?.To ?? long.MaxValue, movie.Length - 1L);
            if (start > end) return new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
            var body = new MeteredStream(movie, start, end - start + 1, n => Interlocked.Add(ref _bytes, n));
            var response = new HttpResponseMessage(range == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new StreamContent(body)
            };
            response.Headers.AcceptRanges.Add("bytes");
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
            if (range != null) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, movie.Length);
            return response;
        }
    }

    private sealed class MeteredStream(byte[] movie, int start, int count, Action<int> record)
        : MemoryStream(movie, start, count, writable: false)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await base.ReadAsync(buffer, cancellationToken);
            record(read);
            return read;
        }
    }
}
