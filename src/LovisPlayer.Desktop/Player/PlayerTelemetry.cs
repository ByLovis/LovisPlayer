using System.Windows.Automation;
using System.Windows.Media.Animation;
using LovisPlayer.Playback;

namespace LovisPlayer.Desktop;

internal sealed partial class PlayerWindow
{
    private PlaybackFormats _visibleFormats;
    private double _badgeUntil;
    private MediaDownloadRate? _networkRate;
    private long? _networkBytesPerSecond;
    private string _networkLabel = "—";

    private void ResetTelemetry()
    {
        _badgeUntil = 0;
        _visibleFormats = default;
        _ui.FormatBadges.BeginAnimation(OpacityProperty, null);
        _ui.FormatBadges.Children.Clear();
        _ui.FormatBadges.Visibility = _ui.Buffered.Visibility = Visibility.Collapsed;
        _ui.Buffered.Width = 0;
        _ui.Spinner.IsIndeterminate = true;
        _networkRate = null;
        _networkBytesPerSecond = null;
        _networkLabel = "—";
        _ui.SetNetworkSpeed(null);
    }

    private void UpdateNetworkSpeed(MediaSession session, PlaybackCache cache)
    {
        var speed = _networkRate?.Sample(Now, session.Received, cache.BytesPerSecond);
        if (_networkBytesPerSecond == speed) return;
        _networkBytesPerSecond = speed;
        // Keep sampling while the HUD is hidden, without formatting or laying
        // out text. Revealing the transport paints the latest sample immediately.
        if (_ui.Bottom.IsVisible) RefreshNetworkBadge();
    }

    private void RefreshNetworkBadge()
    {
        if (_networkRate == null || !_ui.Bottom.IsVisible)
        {
            if (_ui.NetworkBadge.Visibility == Visibility.Visible) _ui.SetNetworkSpeed(null);
            return;
        }
        _networkLabel = _networkBytesPerSecond is long value ? $"{Format.Size(value)}/s" : "—";
        _ui.SetNetworkSpeed(_networkLabel);
        if (_stats.TryGetValue("网速", out var field)) field.Text = _networkLabel;
    }

    private void ShowBuffering(PlaybackSnapshot state)
    {
        // mpv reports progress towards resuming playback only while paused-for-cache.
        _ui.Spinner.IsIndeterminate = state.CachePercent == null;
        _ui.Spinner.Value = state.CachePercent ?? 0;
        Status(state.CachePercent is { } percent ? $"缓冲中  {percent}%" : "缓冲中…");
    }

    private void UpdateTelemetry(PlaybackSnapshot state, MediaSession session)
    {
        UpdateBadges(state, session.Ticket);
        if (!session.IsRemote || _ui.Bottom.Visibility != Visibility.Visible) return;

        // While previewing a seek, keep the last absolute endpoint. Never add the old queue
        // duration to the user's new position while mpv is still opening the target range.
        if (_dragging || _pendingSeek != null || state.Seeking) return;
        var end = state.Cache.BufferedUntil(_ui.Timeline.Value, _duration);
        _ui.Buffered.Width = end is { } time ? Math.Max(0, _ui.Timeline.ActualWidth - 12) * time / _duration : 0;
        _ui.Buffered.Visibility = end == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string BufferDescription(PlaybackSnapshot state)
    {
        string? endpoint = state.Cache.BufferedUntil(state.Position, state.Duration) is { } time
            ? $"{Format.Time(time)}  ·  {Math.Floor(time / state.Duration * 100)}%" : null;
        if (!state.Buffering) return endpoint ?? (state.Duration > 0 ? "等待数据" : "直播");
        return Format.Join(state.CachePercent is { } percent ? $"恢复播放 {percent}%" : "缓冲中…", endpoint);
    }

    private void UpdateBadges(PlaybackSnapshot state, PlaybackTicket? ticket)
    {
        if (_badgeUntil == 0)
        {
            if (!state.Started || state.Seeking || state.Buffering) return;
            _badgeUntil = Now + 3;
        }
        if (Now >= _badgeUntil)
        {
            if (_ui.FormatBadges.Visibility == Visibility.Visible) _ui.FormatBadges.Visibility = Visibility.Collapsed;
            return;
        }

        var formats = PlaybackFormats.Identify(state, ticket);
        if (formats == _visibleFormats) return;
        _visibleFormats = formats;
        var panel = _ui.FormatBadges;
        panel.Children.Clear();
        void Badge(string label, string? name)
        {
            if (name == null) return;
            var badge = Card(Row(Txt(label, 12, "#D0D0D0").Space(right: 8), Txt(name, 13, "#FFFFFF", true)),
                GlassKind.Badge, Corners.Small).Space(left: panel.Children.Count == 0 ? 0 : 8);
            badge.Padding = new(12, 4, 12, 4);
            AutomationProperties.SetName(badge, $"{label} {name}");
            panel.Children.Add(badge);
        }
        Badge("片源", formats.Video);
        Badge("音轨", formats.Audio);
        if (formats == default)
        {
            panel.Visibility = Visibility.Collapsed;
            return;
        }
        if (panel.Visibility == Visibility.Visible) return;
        panel.Visibility = Visibility.Visible;
        if (!SystemParameters.ClientAreaAnimation) return;
        var animation = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(Math.Max(0, _badgeUntil - Now)) };
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0)));
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromPercent(.05)));
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromPercent(.92)));
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
        panel.BeginAnimation(OpacityProperty, animation);
    }
}
