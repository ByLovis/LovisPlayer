using System.Windows.Media.Animation;

namespace LovisPlayer.Desktop.Controls;

// A repeating root clock keeps WPF's timing engine ticking even after its property
// has been detached, until the next collection. Stop it at the visibility boundary.
internal sealed class LoopingRotation
{
    private AnimationClock? _clock;

    public void Start(RotateTransform target, TimeSpan duration, TimeSpan delay = default)
    {
        if (_clock != null) return;
        var spin = new DoubleAnimation(0, 360, duration)
        {
            BeginTime = delay,
            RepeatBehavior = RepeatBehavior.Forever
        };
        _clock = spin.CreateClock();
        target.ApplyAnimationClock(RotateTransform.AngleProperty, _clock);
    }

    public void Stop(RotateTransform target)
    {
        if (_clock == null) return;
        _clock.Controller?.Stop();
        _clock.Controller?.Remove();
        target.ApplyAnimationClock(RotateTransform.AngleProperty, null);
        _clock = null;
    }
}
