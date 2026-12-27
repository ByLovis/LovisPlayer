using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using LovisPlayer.Core;
using LovisPlayer.Desktop;

namespace LovisPlayer.UiTests;

internal static partial class EpisodeShelfTests
{
    private static void CheckSeasonEdits()
    {
        var series = new MediaItem { Type = "Series", Id = "show" };
        var season = new MediaItem { Type = "Season", Id = "specials", IndexNumber = 0 };
        MediaItem Episode(string id, string? parent = "specials") => new()
        {
            Id = id,
            Type = "Episode",
            SeriesId = "show",
            SeasonId = parent,
            ParentIndexNumber = 0,
            UserData = new() { PlaybackPositionTicks = TimeSpan.FromMinutes(7).Ticks, IsFavorite = true }
        };
        var first = Episode("first");
        var other = Episode("other", "regular");
        var whole = WatchEdit.Season(series.Id, season, true);
        WatchEdit? pending = whole;
        var restarts = new List<bool>();
        var playback = new DetailPlayback(series, (_, restart, _, _) => restarts.Add(restart))
        {
            RowSeasonId = season.Id,
            PendingMark = (episode, row) => pending is { } edit && edit.Affects(episode, row) ? edit.Played : null
        };
        if (!playback.Played(first) || playback.Resume(first) != 0 || playback.Played(other) ||
            playback.Resume(other) != 420 || whole.Overlaps(WatchEdit.Episode(other, true)))
            throw new InvalidOperationException("A season edit leaked to an episode with a different season ID.");
        playback.Start(first, [first]);
        playback.Start(other, [other]);
        pending = null;
        playback.OnWatchChanged(whole, false);
        playback.Start(first, [first]);
        if (playback.Played(first) || playback.Resume(first) != 420 || restarts is not [true, false, false])
            throw new InvalidOperationException("Rejected season edit lost the original resume point.");

        // The API returns the same episode as several objects. The second and
        // third copies here arrive after a whole-season edit and a single undo.
        playback.OnWatchChanged(whole, true);
        playback.OnWatchChanged(WatchEdit.Episode(first, false), true);
        var late = Episode("late", null);
        var fresh = Episode("first");
        playback.ApplyEdits([fresh, late, other]);
        if (fresh.UserData is not { Played: false, IsFavorite: true, PlaybackPositionTicks: 0 } ||
            late.UserData is not { Played: true, IsFavorite: true, PlaybackPositionTicks: 0 } || other.Resume != 420)
            throw new InvalidOperationException("Late episodes ignored the latest season or episode edit.");
        playback.OnWatchChanged(whole, true);
        playback.ApplyEdits([fresh]);
        if (!playback.Played(fresh)) throw new InvalidOperationException("An old episode override won over a newer season edit.");
    }

    private static async Task SeasonWatchAsync(MainWindow shell, LibraryHandler handler)
    {
        CheckSeasonEdits();
        var owner = shell.Page;
        var picker = Descendants<ComboBox>(owner).Single(c => AutomationProperties.GetName(c) == "选择季");
        static Button Command(MainWindow.PageContent page, string name) =>
            Descendants<Button>(page).Single(b => AutomationProperties.GetName(b) == name);
        static Button[] Visible(MainWindow.PageContent page) => Cards(page.Episodes!.Value.Shelf);
        static bool Watched(Button b) => AutomationProperties.GetItemStatus(b) == "已观看";
        static bool All(MainWindow.PageContent page, bool played) =>
            Visible(page) is { Length: > 1 } buttons && buttons.All(card => Watched(card) == played);
        static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        var single = Gate();
        var reject = Gate();
        var saving = Gate();
        var writes = new ConcurrentQueue<string>();
        var previous = handler.BeforeReply;
        handler.BeforeReply = async (path, ct) =>
        {
            if (previous != null) await previous(path, ct);
            if (!path.Contains("/PlayedItems/", StringComparison.Ordinal)) return;
            writes.Enqueue(path[(path.LastIndexOf('/') + 1)..]);
            switch (writes.Count)
            {
                case 1: await single.Task.WaitAsync(ct); break;
                case 2:
                    await reject.Task.WaitAsync(ct);
                    throw new HttpRequestException("Season edit rejected by the fixture.");
                case 3: await saving.Task.WaitAsync(ct); break;
            }
        };
        try
        {
            var original = Visible(owner)[0];
            Click(original);
            await UntilAsync(() => shell.Page != owner && shell.Busy.Visibility == Visibility.Collapsed &&
                shell.Page.Episodes?.Shelf.IsLoaded == true && Visible(shell.Page).Length > 1, "Open episode before a season edit");
            var detail = shell.Page;
            var one = Command(detail, "观看状态");
            var watch = Command(detail, "整季标记为已观看");
            var clear = Command(detail, "整季标记为未观看");
            var first = Visible(detail)[0];
            Click(one);
            if (watch.IsEnabled || clear.IsEnabled || !Watched(first))
                throw new InvalidOperationException("Season writes must wait for an overlapping episode write.");
            Click(clear);
            single.SetResult();
            await UntilAsync(() => watch.IsEnabled && clear.IsEnabled && one.IsEnabled, "Both commands for a mixed season");
            Click(clear);
            if (one.IsEnabled || !All(detail, false))
                throw new InvalidOperationException("The pending season reset did not update the episode header and cards together.");
            Click(one);
            reject.SetResult();
            await UntilAsync(() => one.IsEnabled && Watched(first) && !Watched(Visible(detail)[1]),
                "Rejected reset must restore each episode separately");
            Click(shell.BackButton);
            await UntilAsync(() => shell.Page == owner && original.IsLoaded && Watched(original), "Return to the mixed season");

            watch = Command(owner, "整季标记为已观看");
            clear = Command(owner, "整季标记为未观看");
            Click(watch);
            Click(watch);
            if (!All(owner, true) || one.IsEnabled || clear.IsEnabled || !ReferenceEquals(original, Visible(owner)[0]))
                throw new InvalidOperationException("Season badges, duplicate protection or the cached episode header are out of sync.");
            await UntilAsync(() => writes.Count == 3, "Single season request");
            picker.SelectedIndex = 1;
            if (watch.IsEnabled || clear.IsEnabled) throw new InvalidOperationException("Commands remained active while switching seasons.");
            await UntilAsync(() => owner.Episodes?.Season == "Season-2" && watch.IsEnabled && All(owner, false),
                "Switch to an independent season during a write");
            saving.SetResult();
            await UntilAsync(() => one.IsEnabled, "A hidden season completed its edit");
            if (!All(owner, false) || !watch.IsEnabled || clear.IsEnabled)
                throw new InvalidOperationException("A late response overwrote the newly selected season.");
            Click(watch);
            await UntilAsync(() => clear.IsEnabled && All(owner, true), "Mark the second season");
            Click(clear);
            await UntilAsync(() => watch.IsEnabled && All(owner, false), "Reset the second season");
            picker.SelectedIndex = 0;
            await UntilAsync(() => owner.Episodes?.Season == "Season-1" && clear.IsEnabled && All(owner, true),
                "Restore a marked season");
            Click(shell.NextButton);
            await UntilAsync(() => shell.Page == detail && first.IsLoaded && All(detail, true) && one.IsEnabled,
                "Cached episode reflects a confirmed season edit");
            Click(one);
            await UntilAsync(() => one.IsEnabled && !Watched(first) && Watched(Visible(detail)[1]), "One exception in a marked season");
            Click(shell.BackButton);
            // SwitchPage makes the cached page current before WPF mounts its
            // cards. Only click when the command is really reachable again.
            await UntilAsync(() => shell.Page == owner && owner.IsLoaded && clear.IsVisible && clear.IsLoaded &&
                watch.IsEnabled && clear.IsEnabled && Visible(owner) is [var restored, var next, ..] &&
                restored.IsLoaded && !Watched(restored) && Watched(next), "Cached mixed season");
            Click(clear);
            if (clear.IsEnabled || !All(owner, false))
                throw new InvalidOperationException("The restored season did not enter its pending reset.");
            await UntilAsync(() => watch.IsEnabled && All(owner, false), "Reset the first season");
            if (!writes.SequenceEqual(new[] { "Episode-1", "Season-1", "Season-1", "Season-2", "Season-2", "Episode-1", "Season-1" }))
                throw new InvalidOperationException("Unexpected season edit targets: " + string.Join(", ", writes));
            Console.WriteLine("PASS  Season watch/reset, progress rollback, late rows, single overrides, cached pages and independent switches.");
        }
        finally
        {
            single.TrySetResult();
            reject.TrySetResult();
            saving.TrySetResult();
            handler.BeforeReply = previous;
        }
    }
}
