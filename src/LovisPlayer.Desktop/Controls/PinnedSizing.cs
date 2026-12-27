namespace LovisPlayer.Desktop.Controls;

/// <summary>Constrain a Win32 WM_SIZING drag in physical screen pixels.</summary>
internal static class PinnedSizing
{
    internal static PixelRect ResizePinned(this PixelRect origin, PixelRect proposed, int edge,
        double aspect, int minimum, PixelRect? work)
    {
        // WMSZ_* values differ from the HT* values returned by WM_NCHITTEST.
        const int left = 1, right = 2, top = 3, topLeft = 4, topRight = 5,
            bottom = 6, bottomLeft = 7, bottomRight = 8;
        if (edge is < left or > bottomRight || !double.IsFinite(aspect) || aspect <= 0 ||
            origin.Width <= 0 || origin.Height <= 0) return origin;

        bool west = edge is left or topLeft or bottomLeft;
        bool east = edge is right or topRight or bottomRight;
        bool north = edge is top or topLeft or topRight;
        bool south = edge is bottom or bottomLeft or bottomRight;

        // Express both displacements in units of height. If the axes pull in
        // opposite directions, cancel their overlap. Switching abruptly from
        // growing to shrinking at the diagonal would make the window jump.
        double dx = west ? origin.Left - proposed.Left : east ? proposed.Right - origin.Right : 0;
        double dy = north ? origin.Top - proposed.Top : south ? proposed.Bottom - origin.Bottom : 0;
        if (dx == 0 && dy == 0) return origin;
        double requested = origin.Height + dy;
        if (dx * dy < 0) requested += dx / aspect;
        else if (dx != 0 && Math.Abs(dx) >= Math.Abs(dy) * aspect) requested = (origin.Width + dx) / aspect;
        // A portrait title fitted into a small landscape pin can be narrower
        // than the normal grip limit. Let it grow from that size without a jump.
        minimum = Math.Min(minimum, Math.Min(origin.Width, origin.Height));
        double minHeight = Math.Max(minimum, minimum / aspect);
        if (work is { Width: > 0, Height: > 0 } area)
        {
            // Anchor the opposite corner or edge. If that anchor is already
            // off screen, keep enough of the window to reach the unpin button.
            int horizontal = west ? origin.Right - area.Left : east ? area.Right - origin.Left : area.Width;
            int vertical = north ? origin.Bottom - area.Top : south ? area.Bottom - origin.Top : area.Height;
            requested = Math.Min(requested, Math.Min(vertical, horizontal / aspect));
        }

        int maxWidth = Math.Max(1, work?.Width ?? int.MaxValue);
        int maxHeight = Math.Max(1, work?.Height ?? int.MaxValue);
        double h = Math.Min(Math.Max(minHeight, requested), Math.Min(maxHeight, maxWidth / aspect));
        // Quantize the long side first. Rounding both dimensions separately
        // can leave a half-pixel error that makes the next clip shrink by 1 px.
        int width = Math.Max(1, (int)Math.Round(h * aspect));
        int height = Math.Max(1, (int)Math.Round(aspect >= 1 ? width / aspect : h));
        if (aspect < 1) width = Math.Max(1, (int)Math.Round(height * aspect));
        int x = west ? origin.Right - width : east ? origin.Left : origin.Left + (origin.Width - width) / 2;
        int y = north ? origin.Bottom - height : south ? origin.Top : origin.Top + (origin.Height - height) / 2;
        if (work is { Width: > 0, Height: > 0 } bounds)
        {
            x = Math.Clamp(x, bounds.Left, bounds.Right - width);
            y = Math.Clamp(y, bounds.Top, bounds.Bottom - height);
        }
        return new(x, y, x + width, y + height);
    }
}
