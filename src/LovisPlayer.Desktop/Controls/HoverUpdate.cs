namespace LovisPlayer.Desktop.Controls;

/// <summary>Coalesce transient hover paints in the layered video window.
/// The first sample runs promptly, and the last sample always wins. Clicks,
/// drag gestures, release and the media clock do not go through this queue.</summary>
internal sealed class HoverUpdate
{
    private DispatcherOperation? _queued;
    private List<Action> _requested = new(2);
    private List<Action> _painting = new(2);

    internal void Request(Action change)
    {
        if (!_requested.Contains(change)) _requested.Add(change);
        _queued ??= Dispatcher.CurrentDispatcher.InvokeAsync(Apply, DispatcherPriority.Background);
    }

    private void Apply()
    {
        _queued = null;
        // A pointer crossing the rail updates glass and preview together.
        // Give reentrant requests a fresh queue for the next pass.
        (_painting, _requested) = (_requested, _painting);
        try
        {
            foreach (var paint in _painting) paint();
        }
        finally { _painting.Clear(); }
    }

    internal void Cancel(Action change)
    {
        if (!_requested.Remove(change) || _requested.Count != 0) return;
        _queued?.Abort();
        _queued = null;
    }
}
