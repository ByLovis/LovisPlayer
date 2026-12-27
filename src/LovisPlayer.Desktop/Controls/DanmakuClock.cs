using System.Diagnostics;

namespace LovisPlayer.Desktop.Controls;

/// <summary>
/// A media clock for a retained visual. WPF timestamps describe animation samples,
/// not physical presentations. Keep a separate monotonic reference to detect a
/// discontinuity without applying normal dispatcher jitter to every position.
/// </summary>
internal sealed class DanmakuClock
{
    private const double ReportTimeout = .55;
    private const double MaxSlew = .04;
    private double _report = double.NaN, _speed = 1, _correction;
    private double _cadence, _phase, _deferred;
    private bool _sourcePaused;
    private long _reportStamp, _frameStamp;
    private TimeSpan? _frameTime;

    public double Position { get; private set; } = double.NaN;
    public bool Paused { get; private set; } = true;
    public double Speed => _speed;
    public long Stamp => _frameStamp;

    public void Reset()
    {
        _report = Position = double.NaN;
        _frameTime = null;
        _sourcePaused = false;
        Paused = true;
    }

    /// <summary>Returns true when the caller must immediately reposition the visuals.
    /// Ordinary decoder updates only adjust the rate of upcoming composition frames.</summary>
    public bool Observe(double seconds, bool paused, double speed, long now, bool animating)
    {
        if (!double.IsFinite(seconds) || seconds < 0) return false;
        if (!double.IsFinite(speed) || speed <= 0) speed = 1;
        bool advanced = seconds != _report;
        bool resumed = _sourcePaused && !paused;
        _sourcePaused = paused;
        double interval = Stopwatch.GetElapsedTime(_reportStamp, now).TotalSeconds;
        // An explicit resume is fresh information even before the next video
        // frame. A silently stalled source must still publish a new sample.
        if (!advanced && !resumed && interval > ReportTimeout) paused = true;
        if (!advanced && paused == Paused && speed == _speed) return false;
        if (advanced || resumed)
        {
            _report = seconds;
            _reportStamp = now;
        }

        double elapsed = Stopwatch.GetElapsedTime(_frameStamp, now).TotalSeconds;
        double error = seconds - (Position + _deferred + elapsed * (_speed + _correction));
        if (!animating || paused || Paused || elapsed > .5 || Math.Abs(error) > .35)
        {
            Position = seconds;
            Paused = paused;
            _speed = speed;
            _correction = _cadence = _phase = _deferred = 0;
            _frameStamp = now;
            _frameTime = null;
            return true;
        }

        // A 24 fps source may repeat one time-pos for several monitor refreshes. Filter
        // only *new* samples and bound the slew rate so a late report cannot stall,
        // reverse or visibly accelerate a comment. A seek resets the anchor above.
        _speed = speed;
        double limit = MaxSlew * speed;
        if (advanced)
        {
            double target = Math.Clamp(error, -limit, limit);
            _correction += (target - _correction) * (1 - Math.Exp(-interval / .25));
        }
        _correction = Math.Clamp(_correction, -limit, limit);
        return false;
    }

    public bool Advance(TimeSpan frame, long now, bool independent = false)
    {
        if (Paused) return false;
        // A detached or blocked source may stop publishing altogether. Release the
        // rendering subscription just as we do for a repeatedly frozen time-pos.
        if (Stopwatch.GetElapsedTime(_reportStamp, now).TotalSeconds > ReportTimeout)
            return Observe(_report, false, _speed, now, true);
        if (frame == _frameTime) return false;
        double elapsed = Stopwatch.GetElapsedTime(_frameStamp, now).TotalSeconds;
        if (independent)
        {
            // DWM has continued sampling the animation while WPF was busy.
            // Keep scheduling on the same wall clock without smoothing it twice.
            Position += Math.Clamp(elapsed, 0, ReportTimeout) * (_speed + _correction);
            _frameStamp = now;
            _frameTime = frame;
            _phase = _cadence = _deferred = 0;
            return true;
        }
        double dt = _frameTime is { } previous ? (frame - previous).TotalSeconds : elapsed;
        _phase += dt - elapsed;
        // A change of time origin or a jump in the animation clock is not a seek.
        if (dt < 0 || Math.Abs(_phase) > .05)
        {
            dt = elapsed;
            _phase = 0;
        }
        dt = Math.Clamp(dt, 0, ReportTimeout);
        double distance = dt * (_speed + _correction);
        if (_cadence > 0 && dt > Math.Max(.033, _cadence * 2.4) && dt < .15)
        {
            // Spread an isolated late frame over later samples. Bound the total
            // outstanding media time, even on sustained overload or at 4x.
            double excess = (dt - Math.Max(.012, _cadence * 1.55)) * _speed;
            double defer = Math.Min(excess, .060 - _deferred);
            _deferred += defer;
            distance -= defer;
        }
        else if (_deferred > 0)
        {
            double catchup = Math.Min(_deferred, dt * (MaxSlew * _speed - _correction));
            _deferred -= catchup;
            distance += catchup;
        }
        if (dt is > .001 and < .15 && _frameTime.HasValue)
            _cadence = _cadence == 0 ? dt : _cadence + (Math.Min(dt, _cadence * 1.75) - _cadence) * .125;
        Position += distance;
        _frameStamp = now;
        _frameTime = frame;
        return true;
    }
}
