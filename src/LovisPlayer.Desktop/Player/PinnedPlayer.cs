using LovisPlayer.Playback;

namespace LovisPlayer.Desktop;

internal sealed partial class PlayerWindow
{
    private bool _pinned;
    private bool _returnToMaximized, _returnToFullscreen;
    private PixelRect _beforePin;

    private void WirePin()
    {
        _ui.Pin.Click += (_, _) => SetPinned(true);
        _ui.Unpin.Click += (_, _) => SetPinned(false);
    }

    private void UpdatePinVisibility()
    {
        if (_closing) return;
        _ui.PinnedAction.Visibility = _pinned && (IsActive || _ui.IsActive)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetPinned(bool enabled, bool remember = true)
    {
        if (_pinned == enabled || _closing || enabled && _error) return;
        CancelTransportGesture();
        ClosePanel();
        _pinned = enabled;
        if (remember) Settings.AlwaysOnTop = enabled;
        if (enabled)
        {
            _returnToFullscreen = _fullscreen;
            _returnToMaximized = WindowState == WindowState.Maximized;
            _ui.SetPinned(true);
            if (_fullscreen) _bounds.ToggleFullScreen();
            if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
            PixelRect.GetWindowRect(_hwnd, out _beforePin);
            _bounds.SetPinned(_beforePin);
            Topmost = true;
            FitPinnedVideo(State);
        }
        else
        {
            Topmost = false;
            if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
            _bounds.SetPinned(null);
            if (_beforePin.Width > 0) _bounds.RestoreWindow(_beforePin);
            if (_returnToMaximized) WindowState = WindowState.Maximized;
            if (_returnToFullscreen) _bounds.ToggleFullScreen();
            _ui.SetPinned(false);
            _ui.Message.Visibility = Visibility.Collapsed;
            RefreshTransport();
        }
        if (_aspect != 0) Run(() => Engine.SetAsync("video-aspect-override", enabled ? "-1" : AspectRatios[_aspect]));
        UpdatePinVisibility();
        Reposition();
        Reveal();
        if (_ui.IsActive) _ui.Surface.Focus();
    }

    private void FitPinnedVideo(PlaybackSnapshot snapshot)
    {
        if (!_pinned || _loading || !snapshot.Loaded || snapshot.LoadId != _loadId ||
            WindowState != WindowState.Normal) return;
        double aspect = snapshot.NativeAspect;
        if (!(aspect > 0) && snapshot.Viewport is { PictureWidth: > 0, PictureHeight: > 0 } viewport)
            aspect = (double)viewport.PictureWidth / viewport.PictureHeight;
        _bounds.FitPinnedVideo(aspect);
    }
}
