namespace LovisPlayer.Desktop;

public partial class MainWindow
{
    // The page is measured once at its destination width. Move just the rows
    // near the viewport from their previous positions using the rail clock.
    private sealed class SidebarRows
    {
        private sealed record Row(FrameworkElement Slot, FrameworkElement Content, double Top,
            HorizontalShelf.RowSize From, TilePanel.WallSize Wall, MatrixTransform Motion);

        private readonly List<Row> _rows = [];
        private readonly PageContent _page;
        private readonly ScrollViewer _scroller;
        private readonly double _distance, _startOffset;
        private double _remaining = 1;

        public SidebarRows(PageContent page, ScrollViewer scroller, SidebarRows? previous, double distance)
        {
            _page = page;
            _distance = distance;
            _scroller = scroller;
            _startOffset = scroller.VerticalOffset;
            double top = scroller.VerticalOffset - 240, bottom = scroller.VerticalOffset + scroller.ActualHeight + 240;
            foreach (FrameworkElement slot in page.Children)
            {
                if (slot == page.Spotlight || !slot.IsVisible || slot.ActualHeight <= 0) continue;
                var item = slot is Border { Child: HorizontalShelf nested } ? nested : slot;
                if (item.RenderTransform != Transform.Identity &&
                    previous?._rows.Any(row => row.Motion == item.RenderTransform) != true) continue;
                double y = VisualTreeHelper.GetOffset(slot).Y + item.RenderTransform.Value.OffsetY;
                if (y > bottom || y + item.ActualHeight < top) continue;
                _rows.Add(new(slot, item, y, item is HorizontalShelf shelf ? shelf.DisplayedRow : default,
                    item is TilePanel { IsPosterWall: true } wall ? wall.DisplayedWall : default, new()));
            }
        }

        public void Attach()
        {
            foreach (var row in _rows) row.Content.RenderTransform = row.Motion;
            _page.SizeChanged += Reflow;
            _scroller.ScrollChanged += Scrolled;
        }

        private void Reflow(object sender, SizeChangedEventArgs e) => Apply();

        private void Scrolled(object sender, ScrollChangedEventArgs e)
        {
            if (e.OriginalSource == _scroller && e.VerticalChange != 0) Apply();
        }

        public void Update(double distance)
        {
            _remaining = Math.Clamp(distance / _distance, 0, 1);
            Apply();
        }

        private void Apply()
        {
            foreach (var row in _rows)
            {
                double top = VisualTreeHelper.GetOffset(row.Slot).Y;
                double y = (row.Top - top + _scroller.VerticalOffset - _startOffset) * _remaining;
                if (row.Content is TilePanel { IsPosterWall: true } wall && _page.IsArrangeValid && _page.IsMeasureValid)
                    wall.MorphWall(row.Wall, _remaining, _startOffset - row.Top - _page.Margin.Top, top + _page.Margin.Top, _scroller);
                if (row.Content is HorizontalShelf shelf)
                    shelf.MorphRow(row.From, _remaining, row.Motion, y);
                else row.Motion.Matrix = new(1, 0, 0, 1, 0, y);
            }
        }

        public void Detach()
        {
            _page.SizeChanged -= Reflow;
            _scroller.ScrollChanged -= Scrolled;
            foreach (var row in _rows)
            {
                if (row.Content is HorizontalShelf shelf) shelf.FinishRowMotion();
                if (row.Content is TilePanel { IsPosterWall: true } wall) wall.FinishWallMotion();
                if (row.Content.RenderTransform == row.Motion) row.Content.RenderTransform = Transform.Identity;
            }
        }
    }
}
