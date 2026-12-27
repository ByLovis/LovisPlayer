using LovisPlayer.Playback;

namespace LovisPlayer.Desktop;

/// <summary>Hold the requested clock until a frame reaches its target, including during slow network seeks.</summary>
internal sealed class PendingSeek(double target, double started, double previous, long restarts = 0)
{
    private double _readySince = started;
    public double Target { get; } = target;

    public bool Settled(PlaybackSnapshot snapshot, double now)
    {
        // A cache pause and a seek can end before the new time-pos event arrives.
        // Count the fallback interval only while mpv could actually deliver frames.
        if (snapshot.Seeking || snapshot.Buffering)
        {
            _readySince = now;
            return false;
        }
        double ready = Math.Max(0, now - _readySince);
        if (Math.Abs(previous - snapshot.Position) < .001 && Math.Abs(previous - Target) > .08)
            return ready >= 8;
        double delta = snapshot.Position - Target;
        double advance = snapshot.Paused ? 0 : Math.Min(2, ready * snapshot.Speed);
        if (delta >= -.16 && delta <= .16 + advance) return true;
        // Some streams can only land on a nearby keyframe. Prefer a decoder restart
        // to an arbitrary timeout, with a final escape for uncooperative demuxers.
        return (snapshot.RestartCount > restarts && ready >= .8) || ready >= 4;
    }
}
