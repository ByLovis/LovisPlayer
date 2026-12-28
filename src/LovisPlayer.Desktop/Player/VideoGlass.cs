using System.Globalization;
using System.Text;
using LovisPlayer.Playback;

namespace LovisPlayer.Desktop;

/// <summary>
/// Send only the resting HUD rectangles to gpu-next. Sampling happens in the
/// existing video pipeline, never through a screen capture or WPF video brush.
/// </summary>
internal sealed class VideoGlass : IDisposable
{
    private const string Off = "lv_frame=0";
    private static readonly string Shader = Path.Combine(AppContext.BaseDirectory, "Assets", "VideoGlass.glsl");
    private readonly PlayerOverlay _ui;
    private readonly MpvPlayer _engine;
    private readonly FrameworkElement[] _panes;
    private readonly VideoGlassBudget _budget = new();
    internal bool Cooling => _budget.Cooling;
    private VideoViewport _viewport;
    private string _applied = Off;
    private bool _firstLoad = true, _priming, _installed, _queued, _busy, _dirty, _stopped;

    internal VideoGlass(PlayerOverlay ui, MpvPlayer engine)
    {
        _ui = ui;
        _engine = engine;
        // Slot indices match Assets/VideoGlass.glsl. The last
        // two are the separately scaled format badges inside the Viewbox.
        _panes = [ui.Drawer, ui.Status, ui.Skip, ui.Message, ui.NetworkBadge, ui.PinnedAction,
            ui.BackGlass, ui.WindowActions, ui.PlaybackGroup, ui.VolumeGroup, ui.MediaGroup, ui.ScreenGroup];
        if (!File.Exists(Shader))
        {
            _stopped = true;
            return;
        }
        _ui.GlassLayoutChanged += Request;
        _ui.BadgeSlot.SizeChanged += Resized;
        _ui.FormatBadges.IsVisibleChanged += Shown;
        foreach (var pane in _panes)
        {
            pane.SizeChanged += Resized;
            pane.IsVisibleChanged += Shown;
        }
    }

    internal Task PrepareAsync()
    {
        if (_stopped || !_firstLoad || !LiquidGlass.CanIlluminate(_ui)) return Task.CompletedTask;
        _firstLoad = false;
        // Have gpu-next compile the pass with the rest of its first frame,
        // before the media clock advances. The 1×0 guard cannot match a picture.
        _priming = true;
        return SetAsync("lv_frame=1");
    }

    internal void Sync(PlaybackSnapshot? state, bool visible = true)
    {
        if (_stopped || _priming && state is { Started: false }) return;
        var next = state is { Loaded: true, Started: true } &&
            state.Diagnostics.Renderer.StartsWith("gpu-next", StringComparison.Ordinal) &&
            _budget.Allow(state, Environment.TickCount64, visible && _installed && !_priming) &&
            visible && LiquidGlass.CanIlluminate(_ui)
            ? state.Viewport : default;
        if (!_priming && _viewport == next) return;
        _priming = false;
        _viewport = next;
        Request();
    }

    private void Resized(object sender, SizeChangedEventArgs e) => Request();
    private void Shown(object sender, DependencyPropertyChangedEventArgs e) => Request();

    private void Request()
    {
        if (_stopped || _queued) return;
        if (_busy) { _dirty = true; return; }
        _queued = true;
        _ui.Dispatcher.InvokeAsync(ApplyAsync, DispatcherPriority.Loaded);
    }

    private Task ApplyAsync()
    {
        _queued = false;
        return _stopped || _priming ? Task.CompletedTask : SetAsync(Describe());
    }

    private async Task SetAsync(string options)
    {
        if (_applied == options) return;
        _busy = true;
        try
        {
            // A disabled OUTPUT hook still splits dithering into another pass.
            // Unregister it entirely during clean playback. Append/remove affect
            // one path, including when the app's directory contains a semicolon.
            if (options == Off && _installed)
            {
                await _engine.SetShaderEnabledAsync(Shader, false);
                _installed = false;
            }
            await _engine.SetAsync("glsl-shader-opts", options);
            if (options != Off && !_installed && !_stopped)
            {
                await _engine.SetShaderEnabledAsync(Shader, true);
                _budget.Attached(_engine.Snapshot.Diagnostics.DroppedFrames);
                _installed = true;
            }
            _applied = options;
        }
        catch (Exception ex) when (ex is MpvException or InvalidOperationException or OperationCanceledException)
        {
            // Old or substituted renderers must remain usable without the optional effect.
            Dispose();
            if (_installed)
                try { await _engine.SetShaderEnabledAsync(Shader, false); }
                catch (Exception error) when (error is MpvException or InvalidOperationException or OperationCanceledException) { }
        }
        finally
        {
            _busy = false;
            if (_dirty) { _dirty = false; Request(); }
        }
    }

    private string Describe()
    {
        var v = _viewport;
        if (v.PictureWidth is <= 0 or > short.MaxValue || v.PictureHeight is <= 0 or > short.MaxValue ||
            !_ui.IsVisible || !LiquidGlass.CanIlluminate(_ui)) return Off;
        var dpi = VisualTreeHelper.GetDpi(_ui);
        if (Math.Abs(_ui.ActualWidth * dpi.DpiScaleX - v.Width) > 1 ||
            Math.Abs(_ui.ActualHeight * dpi.DpiScaleY - v.Height) > 1) return Off;

        // glsl-shader-opts retains omitted values. Always zero unused slots,
        // including the ones now completely over a letterbox or pillarbox.
        var text = new StringBuilder(640);
        text.Append(CultureInfo.InvariantCulture, $"lv_frame={Pack(v.PictureWidth, v.PictureHeight)},lv_scale={dpi.DpiScaleX:0.####}");
        double badgeScale = dpi.DpiScaleX;
        int clearLeftWidth = v.PictureWidth, clearTop = 0, clearBottom = v.PictureHeight;
        bool any = false;
        for (int i = 0; i < _panes.Length + 2; i++)
        {
            var pane = i < _panes.Length ? _panes[i] :
                i - _panes.Length < _ui.FormatBadges.Children.Count ?
                _ui.FormatBadges.Children[i - _panes.Length] as FrameworkElement : null;
            int a = 0, b = 0;
            double radius = 0;
            if (pane is { IsVisible: true, ActualWidth: > 0, ActualHeight: > 0 })
            {
                var lo = pane.TranslatePoint(default, _ui.LayerRoot);
                var hi = pane.TranslatePoint(new(pane.ActualWidth, pane.ActualHeight), _ui.LayerRoot);
                int x = (int)Math.Round(lo.X * dpi.DpiScaleX) - v.Left;
                int y = (int)Math.Round(lo.Y * dpi.DpiScaleY) - v.Top;
                int right = (int)Math.Round(hi.X * dpi.DpiScaleX) - v.Left;
                int bottom = (int)Math.Round(hi.Y * dpi.DpiScaleY) - v.Top;
                if (right > x && bottom > y && x < v.PictureWidth && y < v.PictureHeight && right > 0 && bottom > 0 &&
                    x >= short.MinValue && y >= short.MinValue && right <= short.MaxValue && bottom <= short.MaxValue)
                {
                    // Both badges share a uniform DownOnly Viewbox. Their corner
                    // radius and sampling distance inherit its unrounded scale.
                    if (i >= _panes.Length) badgeScale = dpi.DpiScaleY * (hi.Y - lo.Y) / pane.ActualHeight;
                    a = Pack(x, y);
                    b = Pack(right, bottom);
                    // Pass the actual WPF radius in DIP with the layout. This
                    // also covers separately scaled badges in the Viewbox.
                    radius = pane switch
                    {
                        LiquidGlass glass => glass.Radius,
                        Border badge => badge.CornerRadius.TopLeft,
                        _ => 0
                    };
                    any = true;
                    if (bottom <= v.PictureHeight / 2) clearTop = Math.Max(clearTop, bottom);
                    else if (y >= v.PictureHeight / 2) clearBottom = Math.Min(clearBottom, y);
                    else clearLeftWidth = Math.Max(0, Math.Min(clearLeftWidth, x));
                }
            }
            text.Append(CultureInfo.InvariantCulture, $",lv_a{i}={a},lv_b{i}={b},lv_r{i}={radius:0.####}");
        }
        if (!any) return Off;
        text.Append(CultureInfo.InvariantCulture, $",lv_badge_scale={badgeScale:0.####},lv_free_y={Pack(clearTop, clearBottom)},lv_free_x={clearLeftWidth}");
        return text.ToString();
    }

    private static int Pack(int x, int y) => (x & 0xFFFF) | (y << 16);

    public void Dispose()
    {
        if (_stopped) return;
        _stopped = true;
        _ui.GlassLayoutChanged -= Request;
        _ui.BadgeSlot.SizeChanged -= Resized;
        _ui.FormatBadges.IsVisibleChanged -= Shown;
        foreach (var pane in _panes)
        {
            pane.SizeChanged -= Resized;
            pane.IsVisibleChanged -= Shown;
        }
    }
}
