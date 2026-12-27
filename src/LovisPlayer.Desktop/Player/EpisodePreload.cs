using System.Diagnostics;
using LovisPlayer.Playback;

namespace LovisPlayer.Desktop;

internal sealed partial class PlayerWindow
{
    // At most one speculative session. Only the foreground session owns an engine, a clock,
    // subtitles, danmaku and progress reporting. All transitions are on the window dispatcher.
    private sealed class EpisodePreload(PlayerServices app, PlayItem next, string series, long budget)
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly MediaVersionPreference _preference = app.Settings.VersionPreference;
        private readonly MediaSession _session = new(app, next);
        private readonly long _started = Stopwatch.GetTimestamp();
        private Task _work = Task.CompletedTask;
        private Task? _cleanup;
        public bool Expired => Stopwatch.GetElapsedTime(_started) > TimeSpan.FromMinutes(30);
        public bool Stopped => _cleanup != null;
        private bool _failed;
        private bool _taken;
        public volatile bool Defer;

        public bool Matches(PlayItem candidate) => ReferenceEquals(next, candidate) &&
            app.Settings.VersionPreference == _preference && budget == Budget(app.Settings.Player);

        public string Description => _failed || Stopped ? "切集时正常加载" :
            _work.IsCompletedSuccessfully ? $"已就绪  ·  {Format.Size(_session.PreloadedBytes)}" :
            Defer ? "等待当前集缓冲" : _session.PreloadedBytes > 0
                ? $"{Format.Size(_session.PreloadedBytes)} / {Format.Size(budget)}" : "准备中";

        public void Start() => _work = ReadAsync(_stop.Token);

        private async Task ReadAsync(CancellationToken ct)
        {
            try
            {
                await _session.PrepareAsync(ct);
                ct.ThrowIfCancellationRequested();
                if (_session.Media is not { IsEpisode: true } item || item.SeriesId != series || item.Id != next.Path ||
                    await _session.PreloadAsync(budget, () => Defer, ct) == 0) _failed = true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Retain the failed attempt as a sentinel. The timer must not retry every 120 ms.
                _failed = true;
            }
            if (_failed && !_taken) await _session.DisposeAsync();
        }

        public MediaSession? Take()
        {
            if (_failed || Stopped || Expired || _session.PreloadedBytes == 0) return null;
            _taken = true;
            return _session;
        }

        public Task StopAsync() => _cleanup ??= CleanupAsync();

        private async Task CleanupAsync()
        {
            try
            {
                await _stop.CancelAsync();
                await _work;
            }
            finally
            {
                _stop.Dispose();
                if (!_taken) await _session.DisposeAsync();
            }
        }
    }

    private EpisodePreload? _preload;
    private static long Budget(PlaybackOptions settings) => settings.CacheLimitMiB * 1024L * 1024;

    private void SetPreload(bool value)
    {
        Settings.PreloadNextEpisode = value;
        if (!value) EndPreload();
        _app.Save();
    }

    private MediaSession? EndPreload(PlayItem? promote = null)
    {
        if (_preload is not { } current) return null;
        _preload = null;
        var session = promote != null && Settings.PreloadNextEpisode && current.Matches(promote) ? current.Take() : null;
        // A slow speculative connection cannot hold the next user-initiated load hostage.
        if (!current.Stopped) TrackCleanup(current.StopAsync());
        return session;
    }

    private void UpdatePreload(PlaybackSnapshot state)
    {
        if (!Settings.PreloadNextEpisode || _index + 1 >= _items.Count || _session?.Item is not
            { IsTest: false, Source: { Kind: SourceKind.Emby } server, Media: { IsEpisode: true, SeriesId: { Length: > 0 } series } })
        {
            if (_preload != null) EndPreload();
            return;
        }
        var next = _items[_index + 1];
        if (_preload != null && !_preload.Matches(next)) EndPreload();
        if (next.IsTest || next.Source != server || next.Media is not { IsEpisode: true } episode ||
            episode.SeriesId != series || next.Path == _session.Item.Path) return;

        // Use the decoded clock, never a hover position, a scrub preview or an unconfirmed seek.
        var cache = state.Cache;
        bool busy = !state.Started || _dragging || _pendingSeek != null || state.Seeking || state.Buffering ||
            !double.IsFinite(state.Duration) || state.Duration <= 0 || !double.IsFinite(state.Position);
        bool defer = busy || (!cache.Eof && cache.Seconds is > 0 and < 2 && state.Duration - state.Position > 2);
        if (_preload != null)
        {
            _preload.Defer = defer;
            if (!_preload.Stopped && _preload.Expired) TrackCleanup(_preload.StopAsync());
        }
        if (busy) return;
        if (state.Position < state.Duration * .8)
        {
            // Re-arm after a deliberate backward seek, with hysteresis for noisy media clocks.
            if (_preload != null && state.Position < state.Duration * .78) EndPreload();
            return;
        }
        if (_preload != null || defer) return;
        _preload = new(_app, next, series, Budget(Settings));
        _preload.Start();
    }
}
