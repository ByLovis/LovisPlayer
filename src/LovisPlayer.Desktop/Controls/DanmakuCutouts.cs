namespace LovisPlayer.Desktop.Controls;

/// <summary>The same HUD footprint drives the WPF and independent comment planes.</summary>
internal readonly record struct DanmakuCutouts(Rect Drawer, Rect Badge, double BadgeRadius)
{
    public Geometry? Clip(Size viewport)
    {
        if (Drawer.IsEmpty && Badge.IsEmpty) return null;
        Geometry area = new RectangleGeometry(new Rect(viewport));
        if (!Drawer.IsEmpty)
            area = new CombinedGeometry(GeometryCombineMode.Exclude, area, new RectangleGeometry(Drawer));
        if (!Badge.IsEmpty)
            area = new CombinedGeometry(GeometryCombineMode.Exclude, area,
                new RectangleGeometry(Badge, BadgeRadius, BadgeRadius));
        area.Freeze();
        return area;
    }

    // DirectComposition clips the *visible* parts of a glyph with rectangles. Keep
    // those rectangles disjoint, even with the drawer open, so no pixel is drawn
    // twice. Compute this list only when the HUD geometry or the DPI changes.
    public List<Rect> Bands(Size viewport, double dpi)
    {
        var areas = new List<Rect>
        {
            new(0, 0, Math.Ceiling(viewport.Width * dpi), Math.Ceiling(viewport.Height * dpi))
        };
        if (!Drawer.IsEmpty)
            Cut(areas, new(new Point(Math.Floor(Drawer.Left * dpi), Math.Floor(Drawer.Top * dpi)),
                new Point(Math.Ceiling(Drawer.Right * dpi), Math.Ceiling(Drawer.Bottom * dpi))), 0);
        if (!Badge.IsEmpty)
            Cut(areas, new(new Point(Math.Round(Badge.Left * dpi), Math.Round(Badge.Top * dpi)),
                new Point(Math.Round(Badge.Right * dpi), Math.Round(Badge.Bottom * dpi))), BadgeRadius * dpi);
        return areas;
    }

    private static void Cut(List<Rect> areas, Rect hole, double radius)
    {
        radius = Math.Clamp(radius, 0, Math.Min(hole.Width, hole.Height) * .5);
        for (int i = areas.Count - 1; i >= 0; i--)
        {
            var row = areas[i];
            var cut = Rect.Intersect(row, hole);
            if (cut.IsEmpty || cut.Width <= 0 || cut.Height <= 0) continue;
            areas.RemoveAt(i);
            if (row.Top < cut.Top) areas.Add(new(row.Left, row.Top, row.Width, cut.Top - row.Top));
            if (cut.Bottom < row.Bottom) areas.Add(new(row.Left, cut.Bottom, row.Width, row.Bottom - cut.Bottom));
            if (row.Left < cut.Left) areas.Add(new(row.Left, cut.Top, cut.Left - row.Left, cut.Height));
            if (cut.Right < row.Right) areas.Add(new(cut.Right, cut.Top, row.Right - cut.Right, cut.Height));
            if (radius > 0) RestoreCorners(areas, hole, cut, radius);
        }
    }

    // Restore only the tiny wedges *outside* the rounded badge. Sample at
    // physical pixel centers and coalesce adjacent rows with the same extent.
    // The resulting clips share existing glyph textures and their linear clock.
    private static void RestoreCorners(List<Rect> areas, Rect hole, Rect cut, double radius)
    {
        void Add(double x, double y, int w, int h)
        {
            var visible = Rect.Intersect(new(x, y, w, h), cut);
            if (visible.Width > 0 && visible.Height > 0) areas.Add(visible);
        }

        int start = 0, width = 0;
        for (int y = 0; y <= Math.Ceiling(radius); y++)
        {
            double dy = Math.Max(0, radius - y - .5);
            int next = (int)Math.Round(radius - Math.Sqrt(radius * radius - dy * dy));
            if (next == width) continue;
            if (width > 0)
            {
                int height = y - start;
                Add(hole.Left, hole.Top + start, width, height);
                Add(hole.Right - width, hole.Top + start, width, height);
                Add(hole.Left, hole.Bottom - y, width, height);
                Add(hole.Right - width, hole.Bottom - y, width, height);
            }
            if (next == 0) break;
            start = y;
            width = next;
        }
    }
}
