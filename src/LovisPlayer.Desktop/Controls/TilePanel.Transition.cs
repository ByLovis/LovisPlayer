namespace LovisPlayer.Desktop.Controls;

internal sealed partial class TilePanel
{
    internal bool IsPosterWall { get; init; }
    internal readonly record struct WallSize(double Span, double Cell, double Line, double X = 0, double Y = 0);
    private WallSize LayoutWall => new(ActualWidth + gap, (ActualWidth + gap) / _columns,
        _rowHeights.Count > 0 ? _rowHeights[0] + rowGap : 0);
    internal WallSize DisplayedWall => _flow?.Current ?? LayoutWall;
    private WallFlow? _flow;

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (_flow != null) dc.DrawDrawing(_flow.Edges);
    }

    internal void MorphWall(WallSize from, double remaining, double origin, double top, ScrollViewer viewport)
    {
        var to = LayoutWall;
        if (from.Cell <= gap || to.Cell <= gap || from.Line <= rowGap || to.Line <= rowGap || from == to) return;
        if (_flow == null || _flow.Target != to)
        {
            FinishWallMotion();
            // Anchor the visible row instead of reflowing from the first film in
            // the library. This bounds travel even near the end of a long page.
            double center = origin + viewport.ActualHeight * .5;
            int row = origin <= 0 ? 0 : Math.Max(0, (int)Math.Floor((center - from.Y) / from.Line));
            int target = (int)Math.Round((row * from.Span - from.X) / from.Cell / _columns);
            int shift = row - target;
            double correction = target * to.Line - row * from.Line - from.Y;
            var start = new WallSize(from.Span, from.Cell, from.Line,
                from.X - shift * from.Span, from.Y + shift * from.Line);
            _flow = new WallFlow(this, start, to, origin, viewport.ActualHeight, gap, rowGap);
            // On a reversal the logical scroll position already belongs to the
            // former destination. Use the displayed origin for the next request.
            double destination = origin + top + correction;
            if (origin > 0 && Math.Abs(destination - viewport.VerticalOffset) > .5)
                viewport.ScrollToVerticalOffset(destination);
            InvalidateVisual();
        }
        _flow.Update(remaining);
    }

    internal void FinishWallMotion()
    {
        if (_flow == null) return;
        _flow.Release();
        _flow = null;
        Clip = null;
        InvalidateVisual();
    }

    // Treat each row as a clipped section of one continuous strip. A poster
    // wrapping to a different line can briefly be visible at both edges. Only
    // that extra fragment uses a live brush, never another image or control.
    private sealed class WallFlow
    {
        private sealed record Card(Button Button, int Index, int Row, MatrixTransform Motion);
        private sealed record Edge(int Index, int Row, RectangleGeometry Bounds);
        private readonly List<Card> _cards = [];
        private readonly List<Edge> _edges = [];
        private readonly RectangleGeometry _clip = new();
        private readonly WallSize _from;
        private readonly double _gap, _rowGap, _clipHeight;
        public DrawingGroup Edges { get; } = new();
        public WallSize Target { get; }
        public WallSize Current { get; private set; }

        public WallFlow(TilePanel panel, WallSize from, WallSize to, double origin, double height,
            double spacing, double vertical)
        {
            _from = from;
            Target = to;
            _gap = spacing;
            _rowGap = vertical;
            _clipHeight = Math.Max(origin + height, panel.ActualHeight) + Math.Max(from.Line, to.Line);
            panel.Clip = _clip;
            double PriorIndex(int row) => (row * from.Span - from.X) / from.Cell;
            int first = (int)Math.Floor((origin - from.Y) / from.Line) - 2;
            int last = first + 5 + (int)Math.Ceiling(height / Math.Min(from.Line, to.Line));
            using var context = Edges.Open();
            for (int row = first; row <= last; row++)
            {
                int begin = Math.Max(0, (int)Math.Floor(Math.Min(PriorIndex(row), row * panel._columns)));
                int end = Math.Min(panel.Children.Count, (int)Math.Ceiling(Math.Max(PriorIndex(row + 1), (row + 1) * panel._columns)));
                for (int i = begin; i < end; i++)
                {
                    if (panel.Children[i] is not Button { Content: FrameworkElement content } button) continue;
                    if (i / panel._columns == row)
                    {
                        var motion = new MatrixTransform();
                        button.RenderTransform = motion;
                        _cards.Add(new(button, i, row, motion));
                    }
                    else
                    {
                        var bounds = new RectangleGeometry();
                        var brush = new VisualBrush(content)
                        {
                            AutoLayoutContent = false,
                            ViewboxUnits = BrushMappingMode.Absolute,
                            Viewbox = new Rect(content.RenderSize),
                            Stretch = Stretch.Fill
                        };
                        context.DrawGeometry(brush, null, bounds);
                        _edges.Add(new(i, row, bounds));
                    }
                }
            }
        }

        public void Update(double remaining)
        {
            double Mix(double a, double b) => b + (a - b) * remaining;
            Current = new(Mix(_from.Span, Target.Span), Mix(_from.Cell, Target.Cell), Mix(_from.Line, Target.Line),
                _from.X * remaining, _from.Y * remaining);
            double width = Current.Cell - _gap, height = Current.Line - _rowGap;
            _clip.Rect = new Rect(0, 0, Current.Span - _gap, _clipHeight);
            double X(int index, int row) => index * Current.Cell - row * Current.Span + Current.X;
            foreach (var card in _cards)
            {
                var size = card.Button.RenderSize;
                if (size.Width <= 0 || size.Height <= 0) continue;
                var offset = VisualTreeHelper.GetOffset(card.Button);
                card.Motion.Matrix = new(width / size.Width, 0, 0, height / size.Height,
                    X(card.Index, card.Row) - offset.X, card.Row * Current.Line + Current.Y - offset.Y);
            }
            foreach (var edge in _edges)
                edge.Bounds.Rect = new(X(edge.Index, edge.Row), edge.Row * Current.Line + Current.Y, width, height);
        }

        public void Release()
        {
            foreach (var card in _cards)
                if (card.Button.RenderTransform == card.Motion) card.Button.RenderTransform = Transform.Identity;
            Edges.Children.Clear();
        }
    }
}
