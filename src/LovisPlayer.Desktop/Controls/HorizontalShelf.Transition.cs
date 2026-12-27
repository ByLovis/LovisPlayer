namespace LovisPlayer.Desktop.Controls;

internal sealed partial class HorizontalShelf
{
    // Preserve a continuous snapshot of the displayed row, even if a sidebar
    // reversal interrupts the resize before the new layout has reached the screen.
    internal readonly record struct RowSize(double Width, double Height, double Stride, double Offset, double Cover);
    private RowSize? _displayedRow;
    internal RowSize DisplayedRow => _displayedRow ?? LayoutRow;

    private RowSize LayoutRow => new(ActualWidth, ActualHeight, _stride, _view.HorizontalOffset,
        _strip.Children.Count > 0 && _strip.Children[0] is Button { Content: StackPanel body } &&
        body.Children.Count > 0 && body.Children[0] is RatioBox frame ? frame.ActualHeight : 0);

    private readonly MatrixTransform _stripScale = new();
    private readonly MatrixTransform _coverScale = new();
    private readonly MatrixTransform _captionShift = new();
    private readonly RectangleGeometry _cardClip = new();

    // Animate the viewport and pitch independently. If the column count changes,
    // the extra card enters through the right edge from the virtualized margin.
    // The images resize, but captions retain their original point size.
    internal void MorphRow(RowSize from, double remaining, MatrixTransform viewport, double y)
    {
        var to = LayoutRow;
        if (from.Cover <= 0 || to.Cover <= 0 || from.Width <= 0 || to.Width <= 0 ||
            to.Height <= 0 || to.Stride <= _gap || from.Stride <= _gap) return;
        double Blend(double a, double b) => b + (a - b) * remaining;
        var row = new RowSize(Blend(from.Width, to.Width), Blend(from.Height, to.Height),
            Blend(from.Stride, to.Stride), Blend(from.Offset, to.Offset), Blend(from.Cover, to.Cover));
        double sx = row.Width / to.Width, sy = row.Height / to.Height;
        double pitch = row.Stride / to.Stride;
        viewport.Matrix = new(sx, 0, 0, sy, 0, y);
        _stripScale.Matrix = new(pitch / sx, 0, 0, 1 / sy, to.Offset - row.Offset / sx, 0);
        _coverScale.Matrix = new((row.Stride - _gap) / (to.Stride - _gap) / pitch, 0,
            0, row.Cover / to.Cover, 0, 0);
        _captionShift.Matrix = new(1 / pitch, 0, 0, 1, 0, row.Cover - to.Cover);
        _cardClip.Rect = new Rect(0, 0, (row.Stride - _gap) / pitch, row.Height);
        if (_displayedRow == null)
        {
            _strip.RenderTransform = _stripScale;
            foreach (Button card in _strip.Children) TransformCard(card, true);
        }
        _displayedRow = row;
    }

    private void TransformCard(Button card, bool moving)
    {
        if (card.Content is not StackPanel body || body.Children.Count == 0 || body.Children[0] is not RatioBox frame) return;
        card.Clip = moving ? _cardClip : null;
        frame.RenderTransform = moving ? _coverScale : Transform.Identity;
        for (int i = 1; i < body.Children.Count; i++)
            body.Children[i].RenderTransform = moving ? _captionShift : Transform.Identity;
    }

    internal void FinishRowMotion()
    {
        if (_displayedRow == null) return;
        _displayedRow = null;
        _strip.RenderTransform = Transform.Identity;
        foreach (Button card in _strip.Children) TransformCard(card, false);
    }
}
