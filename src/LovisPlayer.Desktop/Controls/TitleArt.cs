using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace LovisPlayer.Desktop.Controls;

/// <summary>The heading stays in the accessibility and layout trees. A late title PNG
/// may change only the pixels inside its reserved space, never the surrounding buttons.</summary>
internal sealed class TitleArt : Grid
{
    internal const int PixelWidth = 960;
    private static readonly DependencyProperty HighContrastProperty = DependencyProperty.Register(
        "HighContrast", typeof(bool), typeof(TitleArt),
        new PropertyMetadata(false, (owner, _) => ((TitleArt)owner).Update()));
    private readonly TextBlock? _title;
    private readonly Artwork _logo;
    private readonly ArtCache _cache;
    private readonly CancellationToken _lifetime;
    private readonly Border _plate = new()
    {
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Center,
        CornerRadius = new(Corners.Panel),
        Visibility = Visibility.Collapsed,
        IsHitTestVisible = false
    };
    private readonly Image _art = new() { Stretch = Stretch.Uniform };
    private CancellationTokenSource? _reader;
    private bool _attempted;
    internal BitmapSource? Graphic => _art.Source as BitmapSource;
    internal bool Settled => _attempted;

    internal TitleArt(TextBlock? heading, Artwork art, ArtCache cache, CancellationToken lifetime)
    {
        _title = heading;
        _logo = art;
        _cache = cache;
        _lifetime = lifetime;
        if (heading != null) Children.Add(heading);
        else
        {
            _plate.CornerRadius = new(Corners.Small);
            _plate.HorizontalAlignment = HorizontalAlignment.Center;
            IsHitTestVisible = false;
        }
        RenderOptions.SetBitmapScalingMode(_art, BitmapScalingMode.HighQuality);
        _plate.Child = _art;
        SetResourceReference(HighContrastProperty, SystemParameters.HighContrastKey);
        Children.Add(_plate);
        Loaded += (_, _) => Update();
        Unloaded += (_, _) => Cancel();
        IsVisibleChanged += (_, _) => Update();
    }

    internal void Fit(double width, double height)
    {
        MinWidth = _plate.MaxWidth = Math.Ceiling(width);
        MinHeight = _plate.MaxHeight = Math.Ceiling(height);
    }

    private void Cancel()
    {
        var previous = _reader;
        _reader = null;
        previous?.Cancel();
    }

    private void Update()
    {
        if (!IsVisible || !IsLoaded) { Cancel(); return; }
        // A retained page can span a system theme change. Hide the image but
        // keep its decoded source so returning to the theme needs no new fetch.
        bool highContrast = (bool)GetValue(HighContrastProperty);
        if (highContrast || _art.Source != null)
        {
            if (highContrast) Cancel();
            _plate.BeginAnimation(OpacityProperty, null);
            _plate.Visibility = highContrast ? Visibility.Collapsed : Visibility.Visible;
            if (_title != null)
            {
                _title.BeginAnimation(OpacityProperty, null);
                _title.Opacity = highContrast ? 1 : 0;
            }
            return;
        }
        if (!_attempted && !_lifetime.IsCancellationRequested && _reader == null) _ = ReadAsync();
    }

    private async Task ReadAsync()
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        _reader = request;
        try
        {
            // Sweeping across a gallery should not enqueue a logo for every card.
            if (_title == null) await Task.Delay(175, request.Token);
            var pending = _cache.GetAsync(_logo, request.Token);
            bool animate = !pending.IsCompletedSuccessfully || _title == null;
            var bitmap = await pending;
            if (request.IsCancellationRequested || _reader != request || !IsVisible || !IsLoaded) return;
            _attempted = true;
            if (bitmap == null) return;
            if (LogoImage.NeedsLight(bitmap))
            {
                _plate.Background = ColorOf("#DDEFEFEF");
                _plate.Padding = _title == null ? new(5, 2, 5, 2) : new(12, 6, 12, 6);
            }
            _art.Source = bitmap;
            _plate.Visibility = Visibility.Visible;
            if (animate) Fade(_plate, 185);
            if (_title == null) return;
            _title.Opacity = 0;
            if (animate && SystemParameters.ClientAreaAnimation)
                _title.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(95))
                {
                    FillBehavior = FillBehavior.Stop
                });
        }
        catch (OperationCanceledException) { }
        finally { if (_reader == request) _reader = null; }
    }
}
