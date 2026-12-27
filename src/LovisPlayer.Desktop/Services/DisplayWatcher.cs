using System.Windows.Interop;
using LovisPlayer.Playback;

namespace LovisPlayer.Desktop.Services;

/// <summary>Refreshes the visible monitor card after moving the window or changing
/// Windows display settings. Querying DXGI and DisplayConfig never blocks layout.</summary>
internal sealed class DisplayWatcher
{
    private readonly Window _window;
    private readonly Func<nint, DisplayInfo> _read;
    private readonly DispatcherTimer _later = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(300) };
    private Action<DisplayInfo>? _update;
    private DisplayInfo? _last;
    private long _sequence;

    internal DisplayWatcher(Window window, Func<nint, DisplayInfo>? read = null)
    {
        _window = window;
        _read = read ?? DisplayInfo.ForWindow;
        window.SourceInitialized += (_, _) =>
        {
            var source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
            source?.AddHook(WindowMessage);
        };
        window.LocationChanged += (_, _) => Schedule();
        window.SizeChanged += (_, _) => Schedule();
        window.Activated += (_, _) => Schedule();
        window.IsVisibleChanged += (_, _) => Schedule();
        window.Closed += (_, _) => Clear();
        _later.Tick += (_, _) =>
        {
            _later.Stop();
            _ = RefreshAsync();
        };
    }

    public void Bind(Action<DisplayInfo> update)
    {
        Clear();
        _update = update;
        if (_last != null) update(_last);
        _ = RefreshAsync();
    }

    public void Clear()
    {
        _later.Stop();
        _update = null;
        _sequence++;
    }

    private nint WindowMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message is 0x007E or 0x02E0 or 0x001A or 0x0219) Schedule();
        return 0;
    }

    private void Schedule()
    {
        if (_update == null) return;
        _later.Stop();
        _sequence++;
        if (_window.IsVisible) _later.Start();
    }

    private async Task RefreshAsync()
    {
        if (_update == null || !_window.IsVisible) return;
        long request = ++_sequence;
        nint window = new WindowInteropHelper(_window).Handle;
        DisplayInfo display;
        try { display = await Task.Run(() => _read(window)); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { display = new(); }
        if (_sequence != request || _update == null) return;
        _last = display;
        _update(display);
    }
}
