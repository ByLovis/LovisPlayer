using System.Windows.Automation;
using System.Windows.Media.Imaging;

namespace LovisPlayer.Desktop.Controls;

/// <summary>One image at a time, independent of the playback queue and watch history.</summary>
internal sealed class PictureViewer : Grid
{
    private readonly PlayerServices _app;
    private readonly LibrarySource _source;
    private readonly IReadOnlyList<LibraryEntry> _items;
    private readonly Action _close;
    private readonly CancellationToken _page;
    private readonly TextBlock _title = Txt("", 15, "Text", true);
    private readonly TextBlock _position = Txt("", 14, "Body");
    private readonly TextBlock _status = Txt("", 13, "Body");
    private readonly Image _photo = new()
    {
        Stretch = Stretch.Uniform,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        RenderTransformOrigin = new(.5, .5)
    };
    private readonly Grid _viewport = new() { ClipToBounds = true, Background = Brushes.Transparent };
    private readonly ScaleTransform _scale = new();
    private readonly TranslateTransform _pan = new();
    private readonly Button _previous, _next, _smaller, _larger, _fit, _retry;
    private CancellationTokenSource? _reader;
    private Point _drag;
    private int _index;

    public PictureViewer(PlayerServices app, LibrarySource source, IReadOnlyList<LibraryEntry> items, int index,
        CancellationToken page, Action close)
    {
        _app = app;
        _source = source;
        _items = items;
        _page = page;
        _close = close;
        Focusable = true;
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Cycle);
        AutomationProperties.SetName(this, "PikPak 图片查看器");
        Background = ColorOf("#0E0F11");
        RowDefinitions.Add(new() { Height = new(64) });
        RowDefinitions.Add(new());
        RowDefinitions.Add(new() { Height = new(72) });

        var header = Sides(_title, Row(_position.Space(20, 0, 20), Symbol(Glyph.Close, "关闭图片", close)));
        header.Background = Brushes.Transparent;
        Children.Add(header.Space(24, 0, 16));
        _photo.RenderTransform = new TransformGroup { Children = { _scale, _pan } };
        RenderOptions.SetBitmapScalingMode(_photo, BitmapScalingMode.HighQuality);
        _viewport.Children.Add(_photo);
        SetRow(_viewport, 1);
        Children.Add(_viewport);
        _viewport.MouseWheel += (_, e) =>
        {
            e.Handled = true;
            Zoom(e.Delta > 0 ? 1.25 : .8, e.GetPosition(_viewport));
        };
        _viewport.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2) { if (_scale.ScaleX == 1) Zoom(2, e.GetPosition(_viewport)); else Fit(); }
            else if (_scale.ScaleX > 1)
            {
                _drag = e.GetPosition(_viewport);
                _viewport.CaptureMouse();
            }
        };
        _viewport.MouseMove += (_, e) =>
        {
            if (!_viewport.IsMouseCaptured) return;
            var point = e.GetPosition(_viewport);
            Pan(_pan.X + point.X - _drag.X, _pan.Y + point.Y - _drag.Y);
            _drag = point;
        };
        _viewport.MouseLeftButtonUp += (_, _) => _viewport.ReleaseMouseCapture();
        _viewport.SizeChanged += (_, _) => Fit();

        _previous = Symbol(Glyph.Left, "上一张", () => Move(-1));
        _next = Symbol(Glyph.Right, "下一张", () => Move(1));
        _smaller = Symbol(Glyph.Minus, "缩小图片", () => Zoom(.8));
        _larger = Symbol(Glyph.Add, "放大图片", () => Zoom(1.25));
        _fit = Btn("适应窗口", Fit, "Quiet");
        _fit.MinWidth = 96;
        _retry = Btn("重新加载", () => Show(_index), "InlineAction", Glyph.Refresh);
        var commands = Row(_previous, _next, new Border { Background = ColorOf("#30FFFFFF"), Width = 1, Height = 16 }
            .Space(10, 0, 10), _smaller, _fit, _larger);
        var footer = Sides(Row(_status, _retry.Space(left: 12)), commands).Space(24, 0, 18);
        SetRow(footer, 2);
        Children.Add(footer);
        Show(index);
    }

    private void Move(int direction)
    {
        int next = _index + direction;
        if (next >= 0 && next < _items.Count) Show(next);
    }

    public void Stop()
    {
        _reader?.Cancel();
        _viewport.ReleaseMouseCapture();
        _photo.Source = null;
    }

    private void Show(int index)
    {
        Stop();
        _index = index;
        var entry = _items[index];
        _title.Text = entry.Name;
        _title.ToolTip = entry.Name;
        _position.Text = $"{index + 1} / {_items.Count}";
        _status.Text = "正在加载图片…";
        _retry.Visibility = Visibility.Collapsed;
        _previous.IsEnabled = index > 0;
        _next.IsEnabled = index + 1 < _items.Count;
        AutomationProperties.SetName(_photo, entry.Name);
        Fit();
        _ = ReadAsync(entry);
    }

    private async Task ReadAsync(LibraryEntry entry)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_page);
        _reader = request;
        var ct = request.Token;
        try
        {
            BitmapSource? image;
            string label;
            bool retry = false;
            var art = _app.PikPakArt.For(_source, entry);
            if (art != null && await _app.Art.GetAsync(art, ct, memoryOnly: true) is { } preview && !ct.IsCancellationRequested)
            {
                _photo.Source = preview;
                UpdateButtons();
            }
            try
            {
                image = await _app.PikPakArt.PhotoAsync(_source, entry, ct);
                label = Format.Join(entry.Size is long size ? Format.Size(size) : null, "滚轮缩放，双击切换大小");
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is not OutOfMemoryException)
            {
                image = _photo.Source as BitmapSource ?? (art == null ? null : await _app.Art.GetAsync(art, ct));
                retry = entry.Size is not > PikPakArtwork.PhotoLimit;
                string reason = retry ? "暂时无法读取原图" : "图片超过 32 MiB";
                label = image == null ? reason : reason + "，当前显示预览图";
            }
            if (ct.IsCancellationRequested) return;
            _photo.Source = image;
            _status.Text = label;
            _retry.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
            UpdateButtons();
        }
        catch (OperationCanceledException) { }
        finally { if (_reader == request) _reader = null; }
    }

    private void Fit()
    {
        _viewport.ReleaseMouseCapture();
        _scale.ScaleX = _scale.ScaleY = 1;
        _pan.X = _pan.Y = 0;
        UpdateButtons();
    }

    private void Zoom(double factor, Point? anchor = null)
    {
        if (_photo.Source == null) return;
        double current = _scale.ScaleX, next = Math.Clamp(current * factor, 1, 8);
        if (next <= 1.001) { Fit(); return; }
        var center = new Point(_viewport.ActualWidth / 2, _viewport.ActualHeight / 2);
        var delta = (anchor ?? center) - center;
        _scale.ScaleX = _scale.ScaleY = next;
        Pan(delta.X + (_pan.X - delta.X) * next / current, delta.Y + (_pan.Y - delta.Y) * next / current);
        UpdateButtons();
    }

    private void Pan(double x, double y)
    {
        double dx = Math.Max(0, (_photo.ActualWidth * _scale.ScaleX - _viewport.ActualWidth) / 2);
        double dy = Math.Max(0, (_photo.ActualHeight * _scale.ScaleY - _viewport.ActualHeight) / 2);
        _pan.X = Math.Clamp(x, -dx, dx);
        _pan.Y = Math.Clamp(y, -dy, dy);
    }

    private void UpdateButtons()
    {
        _smaller.IsEnabled = _photo.Source != null && _scale.ScaleX > 1;
        _larger.IsEnabled = _photo.Source != null && _scale.ScaleX < 8;
        _fit.IsEnabled = _photo.Source != null;
        _fit.Content = _scale.ScaleX > 1 ? $"{_scale.ScaleX:0.##}×" : "适应窗口";
        _fit.ToolTip = "适应窗口";
        _viewport.Cursor = _scale.ScaleX > 1 ? Cursors.Hand : Cursors.Arrow;
    }

    public void HandleKey(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape or Key.Back: _close(); break;
            case Key.Left or Key.PageUp: Move(-1); break;
            case Key.Right or Key.PageDown: Move(1); break;
            case Key.Add or Key.OemPlus: Zoom(1.25); break;
            case Key.Subtract or Key.OemMinus: Zoom(.8); break;
            case Key.D0 or Key.NumPad0: Fit(); break;
            default: return;
        }
        e.Handled = true;
    }
}
