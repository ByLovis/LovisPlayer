using System.Windows.Automation;
using LovisPlayer.Playback;

namespace LovisPlayer.Desktop;

internal sealed partial class PlayerWindow
{
    private double _skipDuration, _skipRemaining;
    private double _countFrom = double.NaN;
    private int _countLabel;

    private void UpdateSkipPrompt(PlaybackSnapshot state)
    {
        if (_prompt != null || _openingMedia != 0 || _pendingSeek != null || _dragging ||
            state.Seeking || state.Buffering || !state.Started || _panel != null || WindowState == WindowState.Minimized)
        {
            _countFrom = double.NaN;
            _ui.Skip.Visibility = Visibility.Collapsed;
            return;
        }
        // Seek requires a known duration, even for an explicit server marker.
        var active = !Entry.IsTest && state.Seekable && _duration > 0 && double.IsFinite(_duration)
            ? _skips?.Update(state.Position, Settings.Skip) : null;
        if (active == null)
        {
            _cue = null;
            _ui.Skip.Visibility = Visibility.Collapsed;
            return;
        }

        // An updated duration can move a boundary without starting a new countdown.
        bool changed = _cue == null || active.IsCredits != _cue.IsCredits || active.Mode != _cue.Mode;
        _cue = active;
        bool hold = state.Paused || _ui.AcceptSkip.IsPressed || _ui.DismissSkip.IsPressed || _ui.Skip.IsMouseCaptureWithin;
        if (!hold && active.Mode == SkipMode.Auto)
        {
            AcceptSkip();
            return;
        }

        double speed = double.IsFinite(state.Speed) ? Math.Clamp(state.Speed, .25, 4) : 1;
        // Allow one player tick to commit a short skip before the next chapter or EOF.
        double available = (active.Target - state.Position) / speed - _timer.Interval.TotalSeconds;
        if (changed)
        {
            _countFrom = double.NaN;
            _countLabel = 0;
            _skipDuration = _skipRemaining = Math.Clamp(available, .05, 3);
            bool delayed = active.Mode == SkipMode.Delayed;
            _ui.ResetSkipFill();
            _ui.AcceptSkip.Content = active.Label;
            _ui.AcceptSkip.Padding = new(delayed ? 56 : 20, 0, 16, 0);
            _ui.SkipCountdown.Visibility = delayed ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetHelpText(_ui.AcceptSkip, "按 Enter 立即跳过");
        }
        _ui.Skip.Visibility = Visibility.Visible;
        if (active.Mode != SkipMode.Delayed) return;

        // Use the monotonic clock for the visible three seconds, independent
        // of playback rate and the cadence of mpv's time-position snapshots.
        double now = Now;
        if (!hold && double.IsFinite(_countFrom))
            _skipRemaining = Math.Max(0, Math.Min(_skipRemaining - (now - _countFrom), available));
        if (!hold && _skipRemaining <= 0)
        {
            AcceptSkip();
            return;
        }
        _countFrom = hold ? double.NaN : now;
        _ui.SetSkipFill(1 - _skipRemaining / _skipDuration, _skipRemaining, hold);
        int number = Math.Clamp((int)Math.Ceiling(_skipRemaining), 1, 3);
        if (_countLabel == number) return;
        _countLabel = number;
        _ui.SkipCountdown.Text = $"{number} 秒";
        AutomationProperties.SetHelpText(_ui.AcceptSkip, $"{number} 秒后自动{active.Label}，按 Enter 立即跳过，点忽略可取消");
    }

    private void DismissSkip()
    {
        _skips?.Dismiss();
        _cue = null;
        _ui.Skip.Visibility = Visibility.Collapsed;
    }

    private void AcceptSkip()
    {
        var state = State;
        if (_cue is not { } cue || _panel != null || Settings.Skip == SkipMode.Off || _closing || _loading ||
            _dragging || _pendingSeek != null || !state.Loaded || state.LoadId != _loadId || !state.Seekable ||
            state.Seeking || state.Buffering || _duration <= 0 || !double.IsFinite(_duration) ||
            state.Position < cue.Start || state.Position >= cue.Target) return;
        DismissSkip();
        if (cue.IsCredits && _duration > 0 && cue.Target >= _duration - .2) Finish();
        else Seek(cue.Target, false);
    }
}
