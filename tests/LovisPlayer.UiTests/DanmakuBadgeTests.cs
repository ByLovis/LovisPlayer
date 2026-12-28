using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LovisPlayer.Core;
using LovisPlayer.Desktop;
using LovisPlayer.Desktop.Controls;

namespace LovisPlayer.UiTests;

internal static class DanmakuBadgeTests
{
    public static async Task CaptureCrossingAsync(PlayerOverlay ui, DanmakuOptions original)
    {
        // Sample a real WPF scrolling glyph at a fixed position so the overlay
        // alone is capturable. The video HWND is never read or transformed.
        var layer = ui.Danmaku;
        var read = layer.ReadSnapshot;
        try
        {
            layer.ReadSnapshot = null;
            layer.Sync(0, true);
            var options = new DanmakuOptions { Size = 34, Opacity = .96, MaxRows = 1 };
            layer.ApplyOptions(options);
            layer.SetComments([new DanmakuComment(0, "████████  弹幕穿过网速标签", 0xC8EDFF)]);
            if (layer.DisplayedCount != 1) throw new InvalidOperationException("Missing crossing comment.");
            var visual = (Visual)VisualTreeHelper.GetChild(layer, 0);
            double y = ui.NetworkBadge.TranslatePoint(default, layer).Y + ui.NetworkBadge.ActualHeight * .5;
            double row = Math.Ceiling(options.Size * 1.45) + 4;
            options.Position = (y - 6 - row * .5) / (layer.ActualHeight - 12 - row);
            layer.ApplyOptions(options);
            double start = VisualTreeHelper.GetOffset(visual).X;
            layer.Sync(1, true);
            double step = start - layer.CommittedLeft(0, Stopwatch.GetTimestamp());
            layer.Sync((start + 18) / step, true);
            if (Math.Abs(layer.CommittedLeft(0, Stopwatch.GetTimestamp()) + 18) > 1)
                throw new InvalidOperationException("The sample comment did not cross the badge.");
            await Program.CaptureAsync(ui, "network-corners", 0);
        }
        finally
        {
            layer.Clear();
            layer.ApplyOptions(original);
            layer.ReadSnapshot = read;
        }
    }

    public static void Check()
    {
        int pixels = 0;
        foreach (var scale in new[] { 1d, 1.25, 1.5, 1.75, 2, 2.25, 3, 4 })
        {
            var view = new Size(196, 124);
            double top = 68;
            var badge = new Rect(24, top, 72, Math.Round(22 * scale) / scale);
            var drawer = new Rect(108, 20, 72, 96);
            var cutouts = new DanmakuCutouts(drawer, badge, Corners.Small, Corners.Panel);
            var clip = cutouts.Clip(view)!;
            int width = (int)(view.Width * scale), height = (int)(view.Height * scale);
            // Rasterize a completely filled comment plane. Even a single missing
            // wedge or overlapping translucent DComp band is then detectable.
            var drawing = new DrawingVisual();
            using (var dc = drawing.RenderOpen())
            {
                dc.PushClip(clip);
                dc.DrawRectangle(Brushes.White, null, new Rect(view));
                dc.Pop();
            }
            var frame = new RenderTargetBitmap(width, height, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            frame.Render(drawing);
            var wpf = new byte[4 * width * height];
            frame.CopyPixels(wpf, 4 * width, 0);
            var coverage = new byte[width * height];
            foreach (var area in cutouts.Bands(view, scale))
                for (int y = (int)area.Top; y < (int)area.Bottom; y++)
                    for (int x = (int)area.Left; x < (int)area.Right; x++)
                        if (++coverage[y * width + x] > 1)
                            throw new InvalidOperationException("Overlapping native clips would double the opacity.");
            foreach (var (pane, radius) in new[] { (badge, Corners.Small), (drawer, Corners.Panel) })
                for (int y = (int)(pane.Top * scale) - 2; y < Math.Round(pane.Bottom * scale) + 2; y++)
                    for (int x = (int)(pane.Left * scale) - 2; x < (int)(pane.Right * scale) + 2; x++)
                    {
                        double dx = Math.Max(0, Math.Abs(x + .5 - (pane.Left + pane.Width / 2) * scale) - (pane.Width / 2 - radius) * scale);
                        double dy = Math.Max(0, Math.Abs(y + .5 - (pane.Top + pane.Height / 2) * scale) - (pane.Height / 2 - radius) * scale);
                        double distance = Math.Sqrt(dx * dx + dy * dy) - radius * scale;
                        int index = y * width + x;
                        // WPF shades a fractional boundary, while native rectangular
                        // clips are snapped to physical pixel edges.
                        bool native = coverage[index] == 1, fallback = wpf[4 * index + 3] >= 128;
                        if (Math.Abs(distance) > .001 && native != (distance > 0) ||
                            Math.Abs(distance) > .8 && fallback != (distance > 0))
                            throw new InvalidOperationException($"Corner mismatch at {scale:P0}, {x},{y}. Native {native}, WPF {fallback}, distance {distance:F3}.");
                        pixels++;
                    }
        }
        Console.WriteLine($"PASS  Rounded speed and drawer cutouts across 8 DPI scales, {pixels:N0} pixels, disjoint native bands and WPF alpha.");
    }
}
