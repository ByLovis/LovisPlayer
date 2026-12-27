using LovisPlayer.Playback;

namespace LovisPlayer.Desktop;

/// <summary>Use the existing decoder and renderer counters. A single expensive
/// draw or a seek is not evidence of continuing GPU pressure.</summary>
internal sealed class VideoGlassBudget
{
    private const long StableMs = 10_000;
    private long _load = -1, _restart, _drops, _resumeAt;
    // At most four positive reports can accumulate before the threshold trips.
    private readonly Queue<(long Time, long Count)> _recent = new(4);

    internal bool Cooling => _resumeAt != 0;

    internal void Attached(long dropped)
    {
        // A hidden HUD can be opened between two ticks. Do not charge the newly
        // attached pass for frames dropped while the player was unobstructed.
        _recent.Clear();
        _drops = dropped;
    }

    internal bool Allow(PlaybackSnapshot state, long now, bool applied)
    {
        bool first = state.LoadId != _load;
        long difference = state.Diagnostics.DroppedFrames - _drops;
        bool stableClock = !state.Paused && !state.Seeking && !state.Buffering && state.Started &&
            !first && _restart == state.RestartCount && difference >= 0;
        _load = state.LoadId;
        _restart = state.RestartCount;
        _drops = state.Diagnostics.DroppedFrames;
        if (first) _resumeAt = 0;
        if (Cooling)
        {
            if (!stableClock || difference > 0) _resumeAt = now + StableMs;
            if (now < _resumeAt) return false;
            _resumeAt = 0;
        }

        if (!stableClock || !applied) _recent.Clear();
        else if (difference > 0)
        {
            while (_recent.TryPeek(out var previous) && now - previous.Time > 1000)
                _recent.Dequeue();
            _recent.Enqueue((now, difference));
            long total = 0;
            foreach (var entry in _recent) total += entry.Count;
            if (_recent.Count > 1 && total >= 4)
            {
                // At least two separate reports and four dropped frames in one
                // second with the pass attached. Keep all controls usable.
                _recent.Clear();
                _resumeAt = now + StableMs;
                return false;
            }
        }
        return true;
    }
}
