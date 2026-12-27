namespace LovisPlayer.Desktop.Controls;

/// <summary>
/// A press anywhere on the rail starts one continuous gesture. Standard WPF move-to-point
/// consumes a track click before the thumb can capture it, so the rest of that drag is lost.
/// The automation peer and keyboard range operations remain those of a normal Slider.
/// </summary>
internal sealed class TransportSlider : Slider
{
    internal bool IsScrubbing { get; private set; }
    internal event Action? Started;
    internal event Action<double>? Committed;
    internal event Action? Released;
    internal event Action<double>? Pointed;
    internal event Action? LeftTrack;

    // Keep the end points at the centre of the 12-DIP thumb, matching chapter and cache markers.
    internal double ValueAt(double x) => Minimum +
        (Maximum - Minimum) * Math.Clamp((x - 6) / Math.Max(1, ActualWidth - 12), 0, 1);

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (!IsEnabled || !CaptureMouse()) return;
        e.Handled = true;
        if (Focusable) Focus();
        BeginGesture(e.GetPosition(this).X);
    }

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        // A final move can be delivered with LeftButton already released, just before
        // MouseUp. Let the matching Up commit. Loss of capture cancels the gesture.
        MoveTo(e.GetPosition(this).X);
        if (IsScrubbing) e.Handled = true;
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!IsScrubbing) return;
        e.Handled = true;
        EndGesture(e.GetPosition(this).X);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (IsScrubbing && !IsMouseCaptured) CancelGesture();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (!IsScrubbing) LeftTrack?.Invoke();
    }

    internal void BeginGesture(double x)
    {
        if (!IsEnabled) return;
        IsScrubbing = true;
        Started?.Invoke();
        MoveTo(x);
    }

    internal void MoveTo(double x)
    {
        if (IsScrubbing)
        {
            double value = ValueAt(x);
            if (IsSnapToTickEnabled && TickFrequency > 0 && value < Maximum)
                value = Minimum + Math.Round((value - Minimum) / TickFrequency) * TickFrequency;
            SetCurrentValue(ValueProperty, Math.Clamp(value, Minimum, Maximum));
        }
        Pointed?.Invoke(x);
    }

    internal void EndGesture(double x)
    {
        if (!IsScrubbing) return;
        MoveTo(x);
        Finish(commit: IsEnabled);
    }

    internal void CancelGesture() => Finish(commit: false);

    private void Finish(bool commit)
    {
        bool active = IsScrubbing;
        double requested = Value;
        IsScrubbing = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        LeftTrack?.Invoke();
        if (!active) return;
        if (commit) Committed?.Invoke(requested);
        Released?.Invoke();
    }
}
