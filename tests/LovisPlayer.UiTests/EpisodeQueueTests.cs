using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Services;
using LovisPlayer.Playback;

namespace LovisPlayer.UiTests;

internal static class EpisodeQueueTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private static readonly MediaItem[] First = Enumerable.Range(1, 4).Select(i => Episode(1, i)).ToArray();
    private static readonly MediaItem[] Second = [Episode(2, 1), Episode(2, 2)];

    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("LovisPlayer-episodes-");
        try
        {
            var fixture = new Episodes(await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "HDR10.mp4")));
            using var app = new PlayerServices(root.FullName, new HttpClient(fixture));
            await using var origin = new MediaRelay(app.Http);
            fixture.Video = new Uri(origin.Register(new WebMedia(new Uri("http://127.0.0.1/episode.mp4"))));
            var source = new LibrarySource
            {
                Kind = SourceKind.Emby,
                Address = new Uri(fixture.Video, "/emby/").AbsoluteUri,
                ServerId = "episodes",
                UserId = "viewer",
                Secret = "loopback-fixture"
            };
            app.Settings.Sources.Add(source);
            app.Select(source);
            app.Settings.Player = new PlaybackOptions { AutoNext = true, Resume = true, Mute = true, Skip = SkipMode.Prompt };
            app.Settings.Danmaku.Enabled = false;
            app.Settings.ReportProgress = true;

            var shell = new MainWindow(app)
            {
                Width = 1150,
                Height = 730,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -24000,
                Top = -24000,
                ShowInTaskbar = false,
                ShowActivated = false
            };
            shell.Show();
            try
            {
                await UntilAsync(() => !shell.Busy.IsVisible && ResumeButton(shell.Page) != null,
                    "The synthetic episode was missing from Home.");
                var resume = ResumeButton(shell.Page)!;
                var page = shell.Page;
                Click(resume);
                var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                PlayerWindow? player = null;
                try
                {
                    await UntilAsync(() => (player = Application.Current.Windows.OfType<PlayerWindow>().SingleOrDefault())
                        ?.OwnedWindows.OfType<PlayerOverlay>().Any() == true, "Opening an episode waited for its season.");
                    player!.Closed += (_, _) => closed.TrySetResult();
                    var overlay = player.OwnedWindows.OfType<PlayerOverlay>().Single();
                    await CheckQueueAsync(player, overlay, fixture);
                    Check(!shell.IsVisible, "Library still visible behind the movie.");
                    var elapsed = Stopwatch.StartNew();
                    Click(overlay.GoBack);
                    await UntilAsync(() => shell.IsVisible, "Library did not immediately return.");
                    var delay = elapsed.ElapsedMilliseconds;
                    await fixture.StopReceived.Task.WaitAsync(Timeout);
                    await Task.Delay(120);
                    Check(delay < 1000 && shell.Page == page && resume.IsVisible && !shell.Busy.IsVisible &&
                        !player.IsVisible && !overlay.IsVisible && !closed.Task.IsCompleted,
                        "Exit cleared the library, left video UI visible or waited for the final network response.");
                    Console.WriteLine($"PASS  Library interactive in {delay} ms with final Emby response still held.");
                }
                finally
                {
                    fixture.ReleaseMetadata.TrySetResult();
                    fixture.ReleaseSwitch.TrySetResult();
                    fixture.ReleaseStop.TrySetResult();
                    if (player != null && !closed.Task.IsCompleted)
                    {
                        player.Close();
                        await closed.Task.WaitAsync(Timeout);
                    }
                }
                await UntilAsync(() => !shell.Busy.IsVisible && shell.Page != page && ResumeButton(shell.Page) != null,
                    "The background progress refresh lost its visible page.");
                fixture.CheckSessions();
                await ReopenAsync(shell, fixture, app);
                await CheckLocalRewindAsync(app);
            }
            finally
            {
                shell.Close();
                fixture.ReleaseSeason.TrySetResult();
            }
            Console.WriteLine("PASS  Home resume before episode listing, lazy season expansion, cross-season skip and restricted catalogue.");
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task CheckLocalRewindAsync(PlayerServices app)
    {
        var item = PlayItem.Direct(Path.Combine(AppContext.BaseDirectory, "Assets", "HDR10.mp4"));
        app.Settings.Record(new HistoryEntry { ItemId = item.Path, Title = item.Title, Seconds = 8, Duration = 16 });
        HistoryEntry Saved() => app.Settings.History.Single(h => h.Key == item.Key);
        var playing = new PlaybackSnapshot
        {
            Loaded = true,
            Started = true,
            Seekable = true,
            Paused = true,
            Position = 8,
            Duration = 16,
            RestartCount = 1
        };
        var early = playing with { Position = 0 };
        var confirmed = early with { RestartCount = 2 };
        await using (var brief = new MediaSession(app, item))
        {
            brief.Tick(early, 0);
            brief.SamplePosition(early);
        }
        Check(Saved().Resume == 8, "Briefly opening a file discarded its previous resume point.");
        await using (var pending = new MediaSession(app, item))
        {
            pending.Tick(playing, 0);
            pending.TrackSeek(0, playing.RestartCount, manual: true);
            pending.Tick(early, .1);
            pending.SamplePosition(confirmed with { Buffering = true });
            Check(pending.RecoveryPosition == 8, "A provisional zero overwrote the decoded position.");
        }
        Check(Saved().Resume == 8, "Closing during an unconfirmed rewind cleared the resume point.");
        await using (var rewound = new MediaSession(app, item))
        {
            rewound.Tick(playing, 0);
            rewound.TrackSeek(0, playing.RestartCount, manual: true);
            rewound.SamplePosition(confirmed);
        }
        await using var reopened = new MediaSession(app, item);
        await reopened.PrepareAsync(default);
        Check(Saved().Seconds == 0 && reopened.ResumeAt == 0, "Reopening a rewound local video jumped to its old position.");
        Console.WriteLine("PASS  Brief opens and provisional zeroes preserve local history, confirmed rewind resets it.");
    }

    private static async Task ReopenAsync(MainWindow shell, Episodes fixture, PlayerServices app)
    {
        static PlayerWindow? CurrentPlayer() => Application.Current.Windows.OfType<PlayerWindow>()
            .SingleOrDefault(w => w.IsVisible && !w.IsClosing);
        static MpvPlayer Decoder(PlayerWindow window) => (MpvPlayer)typeof(PlayerWindow)
            .GetProperty("Engine", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        static PlayerOverlay Controls(PlayerWindow window) => window.OwnedWindows.OfType<PlayerOverlay>().Single();
        var page = shell.Page;
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool prepared = false;
        try
        {
            fixture.HoldReplay = true;
            Click(ResumeButton(page)!);
            await UntilAsync(() => CurrentPlayer() is { } player && Controls(player).Timeline.Value > 2.1 && fixture.Count == 9,
                "Missing second session on the original episode.");
            var first = CurrentPlayer()!;
            var engine = Decoder(first);
            var ui = Controls(first);
            Click(ui.Toggle);
            await UntilAsync(() => engine.Snapshot.Paused, "Replay did not pause.");
            ui.Timeline.Value = 8;
            await UntilAsync(() => !engine.Snapshot.Seeking && Math.Abs(engine.Snapshot.Position - 8) < .1,
                "The decoder did not confirm the new position.");
            Click(ui.GoBack);
            await fixture.ReplayStopped.Task.WaitAsync(Timeout);
            Check(shell.IsVisible && !first.IsVisible, "Returning waited for a slow Emby stop.");
            Click(ResumeButton(page) ?? throw new InvalidOperationException("Resume was unavailable after returning."));
            await UntilAsync(() => CurrentPlayer() is { } next && Decoder(next).Snapshot.Position > 7.8,
                "An immediate reopen used stale two-second server progress.");
            var second = CurrentPlayer()!;
            Check(fixture.Count == 9 && !fixture.ReleaseReplay.Task.IsCompleted,
                "A new Emby Start overtook the old Stop.");
            fixture.ReleaseReplay.TrySetResult();
            await UntilAsync(() => fixture.Count == 11 && Application.Current.Windows.OfType<PlayerWindow>().Count() == 1,
                "Deferred reports failed to drain.");
            fixture.CheckReplay();
            Check(shell.Page == page && !shell.IsVisible && second.IsVisible, "Retiring player disturbed the active session.");
            var replayUi = Controls(second);
            var replayEngine = Decoder(second);
            Click(replayUi.Toggle);
            await UntilAsync(() => replayEngine.Snapshot.Paused && replayUi.Timeline.IsEnabled, "Second replay did not pause.");
            var restarts = replayEngine.Snapshot.RestartCount;
            replayUi.Timeline.BeginGesture(6);
            replayUi.Timeline.EndGesture(6);
            await UntilAsync(() => replayEngine.Snapshot is { Paused: true, Seeking: false, Position: < .1 } current &&
                current.RestartCount > restarts, "Clicking the start of the rail did not rewind the decoder.");
            Click(replayUi.GoBack);
            await fixture.SecondReplayStopped.Task.WaitAsync(Timeout);
            Check(app.Settings.History.Single(h => h.ItemId == First[1].Id).Seconds == 0 &&
                app.PendingResume(app.Emby!, First[1].Id) == 0, "The confirmed rewind preserved an obsolete resume point.");

            // Hold a new request in source resolution while the last stop finishes.
            shell.StartWhenReady(async ct =>
            {
                await go.Task.WaitAsync(ct);
                prepared = true;
            });
            fixture.ReleaseSecondReplay.TrySetResult();
            await UntilAsync(() => !Application.Current.Windows.OfType<PlayerWindow>().Any(), "Retiring player was not closed.");
            fixture.CheckRewind();
            go.SetResult();
            await UntilAsync(() => prepared, "Closing a previous player discarded the new open request.");
            Check(shell.Page == page && !shell.Busy.IsVisible, "An old stop replaced the library during a newer open.");
            Console.WriteLine("PASS  Immediate resume, confirmed rewind, ordered server reports and opening during shutdown.");
        }
        finally
        {
            fixture.ReleaseReplay.TrySetResult();
            fixture.ReleaseSecondReplay.TrySetResult();
            go.TrySetResult();
            CurrentPlayer()?.Close();
            await UntilAsync(() => !Application.Current.Windows.OfType<PlayerWindow>().Any(), "Replay fixture failed to close.");
        }
    }

    private static async Task CheckQueueAsync(PlayerWindow player, PlayerOverlay ui, Episodes fixture)
    {
        Button[] Rows() => ui.DrawerItems.Children.OfType<Button>().ToArray();
        bool Playing(MediaItem item) => ui.NameLabel.Text == item.FullTitle && ui.Timeline.Value > item.Resume + .15 &&
            !ui.ErrorButtons.IsVisible && fixture.Started(item);
        void CheckRows(IEnumerable<MediaItem> expected)
        {
            var titles = Rows().Select(row => AutomationProperties.GetName(row).TrimStart("0123456789 ".ToCharArray()));
            Check(titles.SequenceEqual(expected.Select(item => item.FullTitle)),
                "The queue contained out-of-order, duplicate or unrelated episodes.");
        }

        await UntilAsync(() => Playing(First[1]) && fixture.Requested.Count > 0,
            "Playback did not advance while the episode list was held.");
        Check(!ui.Previous.IsEnabled && !ui.Next.IsEnabled, "Siblings appeared before the first catalogue response.");
        void Hover(double fraction) => player.Scrub(6 + (ui.Timeline.ActualWidth - 12) * fraction);
        Check(fixture.ThumbnailPaths.IsEmpty && VisualTreeHelper.GetDrawing(ui.Marks)?.Children.Count >= 2, "Chapter images were prefetched or marks were missing.");
        Hover(.02);
        Hover(.42);
        Hover(.8);
        Check(ui.HoverTime.Text.Contains("尾声", StringComparison.Ordinal), "Server chapter was missing from the seek tooltip.");
        await Task.Delay(220);
        Check(fixture.ThumbnailPaths.IsEmpty && !ui.HoverImage.IsVisible, "Scrubbing fired an abandoned image request.");
        Hover(.43);
        Hover(.44);
        await UntilAsync(() => ui.HoverImage.Source != null && ui.HoverImage.IsVisible, "Chapter still was not rendered.");
        Check(fixture.ThumbnailPaths.SequenceEqual(["8"]) && ui.HoverTime.Text.Contains("第二幕", StringComparison.Ordinal),
            "A chapter image was requested twice or the explicit server index was ignored.");
        Hover(.04);
        await UntilAsync(() => ui.HoverImage.Source != null && fixture.ThumbnailPaths.Count == 2, "Missing array-index still.");
        Check(fixture.ThumbnailPaths.SequenceEqual(["8", "0"]), "Chapter image keys collided or the index fallback was incorrect.");
        Hover(.44);
        await UntilAsync(() => ui.HoverImage.Source != null, "Returning to a chapter lost its still.");
        Check(fixture.ThumbnailPaths.Count == 2, "Returning to a chapter refetched a cached image.");
        Click(ui.Chapters);
        Check(Rows().Any(b => AutomationProperties.GetName(b).Contains("第二幕", StringComparison.Ordinal)),
            "Chapter list and hover title disagreed.");
        Click(ui.CloseDrawer);
        Click(ui.Queue);
        CheckRows([First[1]]);
        fixture.ReleaseSeason.TrySetResult();
        await UntilAsync(() => ui.Previous.IsEnabled && ui.Next.IsEnabled && Rows().Length == First.Length,
            "The open queue did not expand around the playing episode.");
        CheckRows(First);
        Check(Playing(First[1]) && fixture.SeasonQueries == 0, "Queue expansion restarted playback or prefetched a distant season.");

        Click(ui.CloseDrawer);
        Click(ui.Next);
        await fixture.SwitchStopped.Task.WaitAsync(Timeout);
        await fixture.SwitchMetadata.Task.WaitAsync(Timeout);
        ui.Timeline.BeginGesture(ui.Timeline.ActualWidth * .75);
        Check(!ui.Timeline.IsEnabled && !ui.Timeline.IsScrubbing && ui.Timeline.Value == 0,
            "The old timeline still accepted input while resolving the next episode.");
        fixture.ReleaseMetadata.TrySetResult();
        await UntilAsync(() => ui.NameLabel.Text == First[2].FullTitle && ui.Timeline.IsEnabled && ui.Timeline.Value > .15,
            "The next episode waited for the previous stop before decoding.");
        Check(fixture.Count == 1 && !fixture.ReleaseSwitch.Task.IsCompleted && ui.Timeline.Value < 4,
            "The new report overtook the old stop or a stale gesture sought the new episode.");
        fixture.ReleaseSwitch.TrySetResult();
        Console.WriteLine("PASS  Episode switch decoded with the prior stop held and the loading timeline disabled.");
        await UntilAsync(() => Playing(First[2]) && fixture.Requested.Contains("season-2"),
            "Approaching the season end did not fetch the next regular season.");
        Check(ui.HoverImage.Source == null && !ui.SeekTip.IsVisible, "The next episode retained a preview.");
        Console.WriteLine("PASS  Server chapter marks, debounced previews, image indices, cache reuse and episode reset.");
        Click(ui.Queue);
        await UntilAsync(() => Rows().Length == First.Length + Second.Length, "The next regular season was not appended.");
        CheckRows(First.Concat(Second));
        Click(Rows()[3]);
        await UntilAsync(() => Playing(First[3]) && ui.AcceptSkip.IsVisible, "The selected finale did not expose its credits.");
        Click(ui.AcceptSkip);

        // Season 3 is forbidden. The already playable second season must survive the failed lookup.
        await UntilAsync(() => Playing(Second[0]) && fixture.Denied, "Skipping credits did not advance to season 2.");
        double position = ui.Timeline.Value;
        Click(ui.Queue);
        await UntilAsync(() => ui.Timeline.Value > position + .25, "A forbidden catalogue response interrupted playback.");
        Check(Playing(Second[0]) && ui.Previous.IsEnabled && ui.Next.IsEnabled, "The restricted response broke the current episode.");
        CheckRows(First.Concat(Second));
        Check(fixture.Requested.SequenceEqual(["season-1", "season-2", "season-3"]),
            "An unrelated season was queried or a season was added twice.");
    }

    private static Button? ResumeButton(DependencyObject parent)
    {
        // A page refresh can attach the new visual tree before its carousel is
        // loaded. An invisible or unmounted slide deliberately ignores actions.
        if (parent is Button { IsLoaded: true, IsVisible: true, ActualWidth: > 0 } b &&
            AutomationProperties.GetName(b) == "继续播放") return b;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (ResumeButton(VisualTreeHelper.GetChild(parent, i)) is { } found) return found;
        return null;
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task UntilAsync(Func<bool> ready, string error)
    {
        var timer = Stopwatch.StartNew();
        while (!ready())
        {
            if (timer.Elapsed > Timeout) throw new TimeoutException(error);
            await Task.Delay(35);
        }
    }

    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
    }

    private static MediaItem Episode(int season, int number, string series = "show") => new()
    {
        Id = $"{series}-{season}-{number}",
        SeriesName = "离线剧集",
        Name = $"第 {number} 集",
        Type = "Episode",
        SeriesId = series,
        SeasonId = $"season-{season}",
        ParentIndexNumber = season,
        IndexNumber = number,
        RunTimeTicks = TimeSpan.FromSeconds(16).Ticks,
        UserData = (season, number) == (1, 2) ? new() { PlaybackPositionTicks = TimeSpan.FromSeconds(2).Ticks } : null,
        Chapters = (season, number) switch
        {
            (1, 2) => [
                new() { Name = "第一幕", ImageTag = "thumb" },
                new() { Name = "第二幕", ImageTag = "thumb", ChapterIndex = 8, StartPositionTicks = 5 * TimeSpan.TicksPerSecond },
                new() { Name = "尾声", StartPositionTicks = 11 * TimeSpan.TicksPerSecond }
            ],
            (1, 4) => [new() { MarkerType = "CreditsStart", StartPositionTicks = TimeSpan.FromSeconds(.5).Ticks }],
            _ => null
        }
    };

    private sealed class Episodes(byte[] movie) : HttpMessageHandler
    {
        private readonly ConcurrentQueue<(string Id, bool Stop, long Ticks, string Session, string Source)> _reports = new();
        public Uri Video { get; set; } = null!;
        public TaskCompletionSource ReleaseSeason { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SwitchMetadata { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseMetadata { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SwitchStopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSwitch { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool HoldReplay;
        public int Count => _reports.Count;
        public TaskCompletionSource ReplayStopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondReplayStopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseReplay { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSecondReplay { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void CheckReplay()
        {
            var samples = _reports.ToArray();
            Check(samples[9].Stop && Math.Abs(samples[9].Ticks / (double)TimeSpan.TicksPerSecond - 8) < .16 &&
                !samples[10].Stop && samples[10].Ticks >= TimeSpan.FromSeconds(7.8).Ticks,
                "The last confirmed seek was not handed off to the next session.");
        }

        public void CheckRewind()
        {
            var last = _reports.Last();
            Check(last.Id == First[1].Id && last.Stop && last.Ticks == 0 && Count == 12,
                "The zero position was not sent exactly once as the last Emby stop.");
        }

        public TaskCompletionSource ReleaseStop { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StopReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<string> Requested { get; } = new();
        public ConcurrentQueue<string> ThumbnailPaths { get; } = new();
        public int SeasonQueries;
        public volatile bool Denied;
        public bool Started(MediaItem item) => _reports.Any(r => !r.Stop && r.Id == item.Id);

        public void CheckSessions()
        {
            MediaItem[] watched = [First[1], First[2], First[3], Second[0]];
            var reports = _reports.ToArray();
            Check(reports.Select(r => (r.Id, r.Stop)).SequenceEqual(watched.SelectMany(e => new[] { (e.Id, false), (e.Id, true) }))
                && reports.All(r => r.Session == "session-" + r.Id && r.Source == "source-" + r.Id),
                "An Emby start or stop belonged to the wrong episode or media source.");
            Check(reports.Where(r => r.Stop && r.Ticks == First[3].RunTimeTicks).Select(r => r.Id).SequenceEqual([First[3].Id]),
                "Only the episode with an accepted credits skip should be reported as completed.");
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            switch (uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                case ["episode.mp4"]:
                    return Stream(request.Headers.Range?.Ranges.FirstOrDefault());
                case ["emby", "System", "Info", "Public"]:
                    return Json(new { Id = "episodes" });
                case ["emby", "Users", "viewer", "Views" or "Items"]:
                case ["emby", "Shows", "NextUp"]:
                    return Page();
                case ["emby", "Users", "viewer", "Items", "Resume"]:
                    return Page(First[1]);
                case ["emby", "Users", "viewer", "Items", var item]:
                    if (item == First[2].Id)
                    {
                        SwitchMetadata.TrySetResult();
                        await ReleaseMetadata.Task.WaitAsync(ct);
                    }
                    return Json(First.Concat(Second).Single(e => e.Id == item));
                case ["emby", "Items", "show-1-2", "Images", "Chapter", var index]:
                    ThumbnailPaths.Enqueue(index);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(Convert.FromBase64String(
                            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="))
                    };
                case ["emby", "Items", var id, "PlaybackInfo"]:
                    return Json(new
                    {
                        PlaySessionId = "session-" + id,
                        MediaSources = new[] { new { Id = "source-" + id, Container = "mp4", DirectStreamUrl = Video.AbsoluteUri } }
                    });
                case ["emby", "Shows", "show", "Seasons"]:
                    Interlocked.Increment(ref SeasonQueries);
                    return Page(Season(3), Season(0), Season(2, "other"), Season(1), Season(2));
                case ["emby", "Shows", "show", "Episodes"]:
                    string season = System.Web.HttpUtility.ParseQueryString(uri.Query)["SeasonId"] ?? "";
                    Requested.Enqueue(season);
                    if (season == "season-1")
                    {
                        await ReleaseSeason.Task.WaitAsync(ct);
                        return Page(First[0], First[1], First[1], Episode(1, 9, "other"), Episode(0, 1), First[2], First[3]);
                    }
                    if (season == "season-2") return Page(First[3], Second[0], Episode(0, 2), Second[1]);
                    Denied = true;
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);
                case ["emby", "Sessions", "Playing", "Progress"]:
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                case ["emby", "Sessions", "Playing"] or ["emby", "Sessions", "Playing", "Stopped"]:
                    using (var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
                    {
                        var body = json.RootElement;
                        if (!HoldReplay && uri.AbsolutePath.EndsWith("/Stopped", StringComparison.Ordinal) &&
                            body.GetProperty("ItemId").GetString() == First[1].Id)
                        {
                            SwitchStopped.TrySetResult();
                            await ReleaseSwitch.Task.WaitAsync(ct);
                        }
                        if (uri.AbsolutePath.EndsWith("/Stopped", StringComparison.Ordinal) &&
                            body.GetProperty("ItemId").GetString() == Second[0].Id)
                        {
                            StopReceived.TrySetResult();
                            await ReleaseStop.Task.WaitAsync(ct);
                        }
                        if (HoldReplay && uri.AbsolutePath.EndsWith("/Stopped", StringComparison.Ordinal) &&
                            body.GetProperty("ItemId").GetString() == First[1].Id)
                        {
                            if (ReplayStopped.TrySetResult()) await ReleaseReplay.Task.WaitAsync(ct);
                            else
                            {
                                SecondReplayStopped.TrySetResult();
                                await ReleaseSecondReplay.Task.WaitAsync(ct);
                            }
                        }
                        _reports.Enqueue((body.GetProperty("ItemId").GetString()!, uri.AbsolutePath.EndsWith("/Stopped", StringComparison.Ordinal),
                            body.GetProperty("PositionTicks").GetInt64(), body.GetProperty("PlaySessionId").GetString()!,
                            body.GetProperty("MediaSourceId").GetString()!));
                    }
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                default:
                    throw new InvalidOperationException("Unexpected episode fixture request.");
            }
        }

        private static MediaItem Season(int index, string series = "show") => new()
        {
            Id = series == "show" ? $"season-{index}" : "unrelated",
            Type = "Season",
            SeriesId = series,
            IndexNumber = index
        };

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
        private static HttpResponseMessage Page(params MediaItem[] items) => Json(new { Items = items, TotalRecordCount = items.Length });

        private HttpResponseMessage Stream(RangeItemHeaderValue? range)
        {
            int start = checked((int)(range?.From ?? 0));
            int end = (int)Math.Min(range?.To ?? long.MaxValue, movie.Length - 1L);
            if (start > end) return new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
            var result = new HttpResponseMessage(range == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(movie, start, end - start + 1)
            };
            result.Headers.AcceptRanges.Add("bytes");
            result.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
            if (range != null) result.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, movie.Length);
            return result;
        }
    }
}
