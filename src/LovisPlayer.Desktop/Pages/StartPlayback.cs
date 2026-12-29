namespace LovisPlayer.Desktop;

public partial class MainWindow
{
    private PlayerWindow? _player;
    private CancellationTokenSource? _opening;
    private readonly HashSet<PlayerWindow> _retiring = [];
    private bool _shutdownRequested;
    private long _launchId, _interactionId;
    private Action? _cancelRefresh;
    private (long Launch, long PageId, StackPanel Page)? _refreshAfterStop;

    internal void ClaimVisiblePage()
    {
        if (_closed || _player != null) return;
        ++_interactionId;
        _refreshAfterStop = null;
        _cancelRefresh?.Invoke();
    }

    internal async void StartWhenReady(Func<CancellationToken, Task> prepare)
    {
        if (_closed || _shutdownRequested || _player != null) return;
        ClaimVisiblePage();
        ++_launchId;
        var pending = _opening;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(PageToken);
        _opening = request;
        pending?.Cancel();
        try { await prepare(request.Token); }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (OperationCanceledException) { Toast("连接超时，请检查网络后重试。"); }
        catch (Exception e) { Toast(Failure(e)); }
        finally { if (ReferenceEquals(_opening, request)) _opening = null; }
    }

    private void PlayEmby(MediaItem media, bool restart = false, string? version = null,
        IReadOnlyList<MediaItem>? siblings = null, StreamSelection streams = default)
    {
        if (Emby == null) { AddEmby(); return; }
        var client = Emby;
        var list = (siblings ?? []).Where(i => i.IsVideo).Select(i => PlayItem.FromEmby(client.Server, i)).ToList();
        var first = PlayItem.FromEmby(client.Server, media) with { Version = version, Restart = restart, Streams = streams };
        int index = list.FindIndex(i => i.Path == media.Id);
        if (index >= 0) list[index] = first;
        else { list = [first]; index = 0; }
        PlayQueue(list, index);
    }

    private void Resume(HistoryEntry record)
    {
        if (record.SourceId == null) { OpenPaths([record.ItemId], rememberStream: true); return; }
        var source = Options.Sources.FirstOrDefault(x => x.Key == record.SourceId);
        if (source == null) { Toast("媒体源已移除，请重新添加。"); return; }
        StartWhenReady(async ct =>
        {
            if (source.Kind == SourceKind.Emby)
            {
                PlayQueue([new(record.Title, record.ItemId, source)], 0);
            }
            else
            {
                var entries = await _app.Files.BrowseAsync(source, FileLibrary.Parent(record.ItemId), ct);
                ct.ThrowIfCancellationRequested();
                if (entries.FirstOrDefault(i => i.IsPlayable && i.Path == record.ItemId) is { } entry)
                    PlayEntries(source, entries.Where(v => v.IsPlayable).ToList(), entry);
                else PlayQueue([new(record.Title, record.ItemId, source)], 0);
            }
        });
    }

    private void PlayTest() => PlayQueue([new PlayItem("HDR10 测试片  ·  BT.2020 / PQ",
        Path.Combine(AppContext.BaseDirectory, "Assets", "HDR10.mp4")) { IsTest = true }], 0);

    private void PlayQueue(IReadOnlyList<PlayItem> items, int index)
    {
        if (_player != null || items.Count == 0 || _closed || _shutdownRequested) return;
        ClaimVisiblePage();
        _opening?.Cancel();
        // A player launched from a maximized library should restore to its normal size.
        var normal = WindowState == WindowState.Maximized && !RestoreBounds.IsEmpty
            ? RestoreBounds : new Rect(Left, Top, ActualWidth, ActualHeight);
        var player = _player = new PlayerWindow(_app, items, index)
        {
            Width = normal.Width,
            Height = normal.Height,
            Left = normal.Left,
            Top = normal.Top,
            ShowActivated = ShowActivated,
            ShowInTaskbar = ShowInTaskbar,
            WindowStartupLocation = WindowStartupLocation.Manual
        };
        if (WindowState == WindowState.Maximized) player.WindowState = WindowState.Maximized;
        long launch = ++_launchId;
        long interaction = _interactionId;
        long page = _history.CurrentId;
        var origin = Page;
        _refreshAfterStop = null;
        player.ContentRendered += OnRendered;
        player.Leaving += Return;
        player.Closed += OnClosed;
        try { player.Show(); }
        catch
        {
            _player = null;
            player.Close();
            throw;
        }

        void OnRendered(object? sender, EventArgs e)
        {
            player.ContentRendered -= OnRendered;
            if (player == _player && !player.IsClosing && !_closed) Hide();
        }

        void Return()
        {
            player.Leaving -= Return;
            _retiring.Add(player);
            if (player != _player) return;
            _player = null;
            interaction = _interactionId;
            if (player.HasRegularMedia) MarkProgressOutdated();
            if (!_closed && !_shutdownRequested) Show();
        }

        void OnClosed(object? sender, EventArgs e)
        {
            player.Closed -= OnClosed;
            _retiring.Remove(player);
            if (_closed) return;
            if (_shutdownRequested)
            {
                if (_retiring.Count == 0 && _player == null) Dispatcher.BeginInvoke(Close);
                return;
            }
            // Old stop requests can finish out of order, including while a new file is
            // being resolved. A stale refresh would cancel the new preparation's page token.
            if (player.HasRegularMedia && launch == _launchId && interaction == _interactionId &&
                page == _history.CurrentId && origin == Page)
                _refreshAfterStop = (launch, page, origin);
            TryRefreshProgress();
        }
    }

    internal void ScheduleProgressRefresh()
    {
        // Let the restored visual tree render and restore its offsets first. A new
        // interaction or another navigation supersedes this optional background update.
        var page = Page;
        long interaction = _interactionId;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_closed || _player != null || Page != page || interaction != _interactionId) return;
            _refreshAfterStop = (_launchId, _history.CurrentId, page);
            TryRefreshProgress();
        }, DispatcherPriority.ContextIdle);
    }

    private void TryRefreshProgress()
    {
        if (_retiring.Count != 0 || _refreshAfterStop is not { } refresh) return;
        _refreshAfterStop = null;
        if (!_closed && !_shutdownRequested && _player == null && _opening == null &&
            !_searchTimer.IsEnabled && !SearchField.IsKeyboardFocusWithin &&
            refresh.Launch == _launchId && _history.CurrentId == refresh.PageId && Page == refresh.Page &&
            Current.Kind is not (Section.Settings or Section.Sources))
            _ = RefreshAfterPlaybackAsync();
    }

    internal Task RefreshAfterPlaybackAsync() => RenderAsync(Scroller.VerticalOffset, keepVisible: true);

    private void CloseWithPlayers(object? sender, System.ComponentModel.CancelEventArgs args)
    {
        Sheet.DismissOwned(this);
        if (_player == null && _retiring.Count == 0) return;
        args.Cancel = true;
        if (_shutdownRequested) return;
        _shutdownRequested = true;
        _player?.Close();
        Dispatcher.BeginInvoke(() => { if (!_closed) Hide(); });
    }
}
