using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LovisPlayer.Desktop.Controls;

/// <summary>
/// A DirectComposition tree above the video child HWND, below the separate HUD
/// window. Only comment glyphs enter these surfaces. DWM samples their linear
/// motion independently of WPF, including while a layout pass blocks the UI.
/// All drawing, commits and lifetime changes run on the owning dispatcher.
/// </summary>
internal sealed partial class DanmakuComposition : IDisposable
{
    private sealed class Glyph(int width)
    {
        public readonly int Width = width;
        public nint Surface;
        public long Frame, Stamp;
        public float X, Y, Velocity;
        public double Expiry;
        public readonly List<(nint Parent, nint Visual)> Parts = new(1);
    }

    private readonly record struct Band(Box Clip, nint Visual);
    private readonly record struct Bounds(Size Size, DanmakuCutouts Cutouts);
    private readonly Dictionary<int, Glyph> _live = new(DanmakuScheduler.MaxVisible);
    private readonly Dictionary<int, Glyph> _ahead = new();
    private readonly List<Band> _bands = [];
    private double _dpi, _size;
    private int _height;
    private float _stroke;
    private long _lastHealthCheck;
    private nint _health;
    private nint _device, _target, _root, _opacity, _write, _format;
    private Bounds _bounds;
    private long _frame, _anchor;
    private double _alpha, _position, _nominal, _rate;
    private bool _shown;

    internal int Count => _shown ? _live.Count : 0;
    internal long Entries { get; private set; }
    internal long PreparedEntries { get; private set; }

    // The graphics driver may take hundreds of milliseconds to create its first
    // device. Never wait for it on the playback or dispatcher thread.
    internal static Task<DanmakuComposition?> StartAsync() =>
        Task.Run(() =>
        {
            try { return new DanmakuComposition(); }
            catch (Exception ex) when (Unavailable(ex)) { return null; }
        });

    internal static bool Unavailable(Exception ex) => ex is COMException or DllNotFoundException
        or EntryPointNotFoundException or BadImageFormatException or NotSupportedException;

    private DanmakuComposition()
    {
        nint d3d = 0, dxgi = 0, d2d = 0;
        try
        {
            // Hardware driver, BGRA support, D3D11_SDK_VERSION. No decoder device
            // sharing, video readback, display settings or global render switches.
            Check(D3D11CreateDevice(0, 1, 0, 0x20, 0, 0, 7, out d3d, out _, 0));
            Check(Marshal.QueryInterface(d3d, in DxgiDevice, out dxgi));
            Check(D2D1CreateDevice(dxgi, 0, out d2d));
            Check(DCompositionCreateDevice2(d2d, in CompositionDevice, out _device));
            Check(DWriteCreateFactory(0, in WriteFactory, out _write));
            _ = Marshal.QueryInterface(_device, in HealthDevice, out _health);
        }
        catch { Dispose(); throw; }
        finally
        {
            Release(ref d2d);
            Release(ref dxgi);
            Release(ref d3d);
        }
    }

    // Reuse the device across live size and DPI changes. Slider ticks should
    // never cause concurrent driver initializations.
    internal void Configure(double size, double height, double dpi)
    {
        if (_size == size && _dpi == dpi) return;
        _size = size;
        _dpi = dpi;
        _height = (int)Math.Ceiling(height * dpi);
        _stroke = (float)(Math.Clamp(size * .045, .9, 2.6) * dpi);
        _bounds = default;
        DropGlyphs();
        Release(ref _format);
        nint ellipsis = 0;
        try
        {
            Check(Method<NewFormat>(_write, CreateTextFormat)(_write, "Microsoft YaHei UI", 0,
                600, 0, 5, (float)(size * dpi), "zh-CN", out _format));
            Check(Method<Mode>(_format, SetTextAlignment)(_format, 2));
            Check(Method<Mode>(_format, SetParagraphAlignment)(_format, 2));
            Check(Method<Mode>(_format, SetWordWrapping)(_format, 1));
            Check(Method<Ellipsis>(_write, CreateEllipsis)(_write, _format, out ellipsis));
            Check(Method<Trim>(_format, SetTrimming)(_format, new Trimming(1, 0, 0), ellipsis));
        }
        finally { Release(ref ellipsis); }
    }

    internal void Attach(nint owner)
    {
        Check(Method<Target>(_device, CreateTargetForWindow)(_device, owner, 1, out _target));
        Check(Method<Create>(_device, CreateVisual)(_device, out _root));
        Check(Method<Create>(_device, CreateEffect)(_device, out _opacity));
        Check(Method<Put>(_root, SetEffect)(_root, _opacity));
    }

    private Glyph DrawGlyph(in DanmakuSprite sprite)
    {
        var glyph = new Glyph((int)Math.Ceiling(sprite.Width * _dpi));
        try
        {
            // DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_ALPHA_MODE_PREMULTIPLIED.
            Check(Method<Surface>(_device, CreateSurface)(_device, glyph.Width, _height, 87, 1, out glyph.Surface));
            Check(Method<Draw>(glyph.Surface, BeginDraw)(glyph.Surface, 0, in D2DContext, out var context, out var origin));
            nint brush = 0, outline = 0, layout = 0;
            bool clipped = false;
            try
            {
                // BeginDraw can return an offset inside a shared atlas. Limit
                // clears and overhanging glyphs to our own update rectangle.
                var bounds = new Box(origin.X, origin.Y, origin.X + glyph.Width, origin.Y + _height);
                Method<PushClip>(context, PushAxisAlignedClip)(context, bounds, 1);
                clipped = true;
                Method<Erase>(context, Clear)(context, default);
                Method<SetMode>(context, SetTextAntialiasMode)(context, 2); // Grayscale over transparent pixels.
                uint rgb = sprite.Comment.Color;
                byte r = (byte)(rgb >> 16), g = (byte)(rgb >> 8), b = (byte)rgb;
                var color = new Rgba(r / 255f, g / 255f, b / 255f, 1);
                float c = 3 * r + 6 * g + b < 600 ? 1 : 0;
                var makeBrush = Method<Brush>(context, CreateSolidColorBrush);
                Check(makeBrush(context, color, 0, out brush));
                Check(makeBrush(context, new Rgba(c, c, c, 1), 0, out outline));
                var text = sprite.Comment.Text;
                Check(Method<TextLayout>(_write, CreateTextLayout)(_write, text, text.Length,
                    _format, glyph.Width - 2 * _stroke, _height, out layout));
                var draw = Method<DrawLayout>(context, DrawTextLayout);
                float x = origin.X + _stroke, y = origin.Y;
                const int noSnap = 1;
                draw(context, new(x - _stroke, y), layout, outline, noSnap);
                draw(context, new(x + _stroke, y), layout, outline, noSnap);
                draw(context, new(x, y - _stroke), layout, outline, noSnap);
                draw(context, new(x, y + _stroke), layout, outline, noSnap);
                draw(context, new(x, y), layout, brush, noSnap);
            }
            finally
            {
                if (clipped) Method<PopClip>(context, PopAxisAlignedClip)(context);
                Release(ref layout);
                Release(ref brush);
                Release(ref outline);
                Release(ref context);
                Check(Method<Operation>(glyph.Surface, EndDraw)(glyph.Surface));
            }
            return glyph;
        }
        catch { Release(ref glyph.Surface); throw; }
    }

    // Prepare only candidates the scheduler actually admitted. Bound the work
    // per idle dispatcher turn and the resident pixel count for extra surfaces.
    internal void Prepare(ReadOnlySpan<DanmakuSprite> upcoming, double seconds)
    {
        long started = Stopwatch.GetTimestamp();
        foreach (var (index, glyph) in _ahead)
        {
            if (glyph.Expiry > seconds) continue;
            _ahead.Remove(index);
            Release(ref glyph.Surface);
        }
        int remaining = 6, pixels = 0;
        foreach (var glyph in _ahead.Values) pixels += glyph.Width * _height;
        foreach (ref readonly var sprite in upcoming)
        {
            if (sprite.Comment.Seconds <= seconds || _live.ContainsKey(sprite.Index) || _ahead.ContainsKey(sprite.Index)) continue;
            pixels += (int)Math.Ceiling(sprite.Width * _dpi) * _height;
            if (pixels > 4 * 1024 * 1024) break;
            var upcomingGlyph = DrawGlyph(sprite);
            upcomingGlyph.Expiry = sprite.Comment.Seconds;
            _ahead.Add(sprite.Index, upcomingGlyph);
            if (--remaining == 0 || Stopwatch.GetElapsedTime(started).TotalMilliseconds >= 1) break;
        }
    }

    internal void Update(ReadOnlySpan<DanmakuSprite> sprites, double seconds, long stamp, double rate,
        double top, double rowHeight, double alpha, Size size, DanmakuCutouts cutouts, bool reset)
    {
        bool dirty = !_shown;
        // A long, uninterrupted animation can outlive a graphics-device reset
        // without another surface update. Check from the existing sampling loop.
        if (Stopwatch.GetElapsedTime(_lastHealthCheck, stamp).TotalSeconds >= 1)
        {
            _lastHealthCheck = stamp;
            if (_health != 0)
            {
                Check(Method<Health>(_health, CheckDeviceState)(_health, out var valid));
                if (valid == 0) throw new COMException("The comment composition device was lost.");
            }
            else dirty = true;
        }
        if (!_shown) Check(Method<Put>(_target, SetRoot)(_target, _root));
        var bounds = new Bounds(size, cutouts);
        if (_bounds != bounds)
        {
            Partition(bounds);
            dirty = true;
        }
        if (_alpha != alpha)
        {
            Check(Method<Scalar>(_opacity, SetOpacity)(_opacity, (float)alpha));
            _alpha = alpha;
            dirty = true;
        }

        // Retarget only when necessary. An occasional late media sample changes
        // the future slope, never the location of a comment already on screen.
        double elapsed = Stopwatch.GetElapsedTime(_anchor, stamp).TotalSeconds;
        double media = _position + elapsed * _rate;
        bool retime = !_shown || reset || Math.Abs(media - seconds) > .15;
        if (retime)
        {
            media = seconds;
            _rate = rate;
        }
        else if (_nominal != rate || (elapsed > .45 && (Math.Abs(media - seconds) > .012 || _rate != rate)))
        {
            double adjustment = Math.Abs(media - seconds) < .005 ? 0 : Math.Clamp(seconds - media, -.025 * rate, .025 * rate);
            _rate = rate + adjustment;
            retime = true;
        }
        if (retime)
        {
            _position = media;
            _anchor = stamp;
            _nominal = rate;
        }

        _frame++;
        foreach (ref readonly var sprite in sprites)
        {
            int width = (int)Math.Ceiling(sprite.Width * _dpi);
            if (_live.TryGetValue(sprite.Index, out var glyph) && glyph.Width != width)
            {
                Retire(glyph);
                _live.Remove(sprite.Index);
                glyph = null;
            }
            if (glyph == null)
            {
                if (_ahead.Remove(sprite.Index, out var cached) && cached.Width == width)
                {
                    glyph = cached;
                    PreparedEntries++;
                }
                else
                {
                    if (cached != null) Release(ref cached.Surface);
                    glyph = DrawGlyph(sprite);
                }
                _live.Add(sprite.Index, glyph);
                Entries++;
            }
            float y = (float)Math.Round((top + sprite.Row * rowHeight) * _dpi);
            if (retime || glyph.Parts.Count == 0 || y != glyph.Y || glyph.Expiry != sprite.End)
            {
                Place(glyph, sprite, y, media, stamp);
                dirty = true;
            }
            glyph.Frame = _frame;
        }
        if (_live.Count != sprites.Length)
        {
            foreach (var (index, glyph) in _live)
            {
                if (glyph.Frame == _frame) continue;
                Retire(glyph);
                _live.Remove(index);
                dirty = true;
            }
        }
        if (dirty) Check(Method<Operation>(_device, Commit)(_device));
        _shown = true;
    }

    private void Place(Glyph glyph, in DanmakuSprite sprite, float y, double seconds, long stamp)
    {
        if (glyph.Y != y) Detach(glyph);
        glyph.Y = y;
        glyph.X = (float)(sprite.LeftAt(seconds) * _dpi);
        glyph.Velocity = (float)(sprite.Velocity * _rate * _dpi);
        glyph.Stamp = stamp;
        glyph.Expiry = sprite.End;
        if (glyph.Parts.Count == 0)
        {
            foreach (var band in _bands)
            {
                if (y >= band.Clip.Bottom || y + _height <= band.Clip.Top) continue;
                Check(Method<Create>(_device, CreateVisual)(_device, out var part));
                glyph.Parts.Add((band.Visual, part));
                Check(Method<Put>(part, SetContent)(part, glyph.Surface));
                Check(Method<Scalar>(part, SetY)(part, y));
                Check(Method<Insert>(band.Visual, AddVisual)(band.Visual, part, 1, 0));
            }
        }

        nint animation = 0;
        try
        {
            if (glyph.Velocity != 0)
            {
                Check(Method<Create>(_device, CreateAnimation)(_device, out animation));
                Check(Method<BeginAt>(animation, SetAbsoluteBeginTime)(animation, stamp));
                Check(Method<Cubic>(animation, AddCubic)(animation, 0, glyph.X, glyph.Velocity, 0, 0));
                double lifetime = Math.Max(.02, (sprite.End - seconds) / _rate + .1);
                Check(Method<Finish>(animation, EndAnimation)(animation, lifetime, glyph.X + (float)lifetime * glyph.Velocity));
            }
            foreach (var (_, visual) in glyph.Parts)
            {
                if (animation != 0) Check(Method<Put>(visual, SetAnimationX)(visual, animation));
                else Check(Method<Scalar>(visual, SetX)(visual, glyph.X));
            }
        }
        finally { Release(ref animation); }
    }

    // DirectComposition has rectangular clips. Split the exposed area into
    // disjoint bands; parts share one glyph texture and the same animation.
    private void Partition(Bounds bounds)
    {
        foreach (var glyph in _live.Values) Detach(glyph);
        Check(Method<Operation>(_root, RemoveAllVisuals)(_root));
        foreach (var band in _bands) Marshal.Release(band.Visual);
        _bands.Clear();
        foreach (var area in bounds.Cutouts.Bands(bounds.Size, _dpi))
        {
            var rect = new Box((float)area.Left, (float)area.Top, (float)area.Right, (float)area.Bottom);
            Check(Method<Create>(_device, CreateVisual)(_device, out var band));
            _bands.Add(new(rect, band));
            Check(Method<ClipRect>(band, SetClipRect)(band, rect));
            Check(Method<Insert>(_root, AddVisual)(_root, band, 1, 0));
        }
        _bounds = bounds;
    }

    private static void Detach(Glyph glyph)
    {
        foreach (var (parent, part) in glyph.Parts)
        {
            _ = Method<Put>(parent, RemoveVisual)(parent, part);
            Marshal.Release(part);
        }
        glyph.Parts.Clear();
    }

    private static void Retire(Glyph glyph)
    {
        Detach(glyph);
        Release(ref glyph.Surface);
    }

    internal void DiscardPrepared()
    {
        foreach (var glyph in _ahead.Values) Release(ref glyph.Surface);
        _ahead.Clear();
    }

    // Inspect the actual coefficients submitted to DWM. This does not assert
    // that a sample was scanned out at the requested wall timestamp.
    internal double CommittedLeft(int index, long stamp) =>
        _shown && _live.TryGetValue(index, out var glyph)
            ? (glyph.X + glyph.Velocity * Stopwatch.GetElapsedTime(glyph.Stamp, stamp).TotalSeconds) / _dpi
            : double.NaN;

    private void DropGlyphs()
    {
        foreach (var glyph in _live.Values) Retire(glyph);
        _live.Clear();
        DiscardPrepared();
    }

    internal void Hide(bool clear)
    {
        if (clear) DropGlyphs();
        if (!_shown) return;
        Check(Method<Put>(_target, SetRoot)(_target, 0));
        Check(Method<Operation>(_device, Commit)(_device));
        _shown = false;
    }

    public void Dispose()
    {
        if (_target != 0)
        {
            _ = Method<Put>(_target, SetRoot)(_target, 0);
            _ = Method<Operation>(_device, Commit)(_device);
        }
        DropGlyphs();
        foreach (var band in _bands) Marshal.Release(band.Visual);
        _bands.Clear();
        Release(ref _opacity);
        Release(ref _root);
        Release(ref _target);
        Release(ref _health);
        Release(ref _device);
        Release(ref _format);
        Release(ref _write);
    }
}
