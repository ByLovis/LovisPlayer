using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LovisPlayer.UiTests;

/// <summary>Two fictional title treatments. Render once on the test STA, then share
/// only PNG bytes with the mock HTTP workers.</summary>
internal sealed class FixtureLogos
{
    internal const string MovieTag = "tide-1", SeriesTag = "orbit-1";
    internal byte[] Movie { get; } = Render(series: false);
    internal byte[] Series { get; } = Render(series: true);

    private static byte[] Render(bool series)
    {
        const int width = 1080, height = 240;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            if (series)
            {
                // An inclined orbit behind the first pair of characters.
                var mint = new SolidColorBrush(Color.FromRgb(166, 245, 232));
                dc.PushTransform(new RotateTransform(-18, 239, 120));
                dc.DrawEllipse(null, new Pen(mint, 2.8), new Point(239, 120), 226, 65);
                dc.DrawEllipse(mint, null, new Point(239, 185), 5, 5);
                dc.Pop();
                dc.DrawGeometry(Brushes.White, null, Geometry.Parse(
                    "M397,11 Q399,32 417,34 Q399,36 397,57 Q395,36 377,34 Q395,32 397,11 Z"));
                dc.DrawEllipse(mint, null, new Point(761, 212), 3, 3);
                dc.DrawEllipse(Brushes.White, null, new Point(1046, 42), 5, 5);
                Lettering(dc, "星环观测站", "Microsoft YaHei UI, Microsoft YaHei, Noto Sans SC",
                    FontWeights.SemiBold, 166, 205, 120, Color.FromRgb(180, 243, 234));
            }
            else
            {
                // A low sun, with two offset strokes tapering away from the horizon.
                var gold = new SolidColorBrush(Color.FromRgb(255, 218, 163));
                dc.DrawEllipse(gold, null, new Point(540, 197), 11, 11);
                dc.DrawGeometry(null, new Pen(gold, 3.2), Geometry.Parse(
                    "M38,216 C278,225 384,201 548,217 S809,224 1042,209"));
                dc.DrawGeometry(null, new Pen(Brushes.Ivory, 1.8), Geometry.Parse(
                    "M309,224 C420,213 473,218 577,228"));
                Lettering(dc, "潮汐以外", "STZhongsong, SimSun, Noto Serif CJK SC, Microsoft YaHei UI",
                    FontWeights.Normal, 194, 258, 106, Color.FromRgb(252, 224, 186));
            }
        }
        var pixels = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        pixels.Render(visual);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(pixels));
        using var output = new MemoryStream();
        png.Save(output);
        return output.ToArray();
    }

    private static void Lettering(DrawingContext dc, string title, string family, FontWeight weight,
        double size, double spacing, double centerY, Color shade)
    {
        var face = new Typeface(new FontFamily(family), FontStyles.Normal, weight, FontStretches.Normal);
        var ink = new LinearGradientBrush(Colors.White, shade, 90);
        var edge = new Pen(ink, 1.4) { LineJoin = PenLineJoin.Round };
        // Center the ink, not the advance box. CJK fallback fonts have different side bearings.
        for (int i = 0; i < title.Length; i++)
        {
            var glyph = new FormattedText(title[i].ToString(), CultureInfo.GetCultureInfo("zh-CN"),
                FlowDirection.LeftToRight, face, size, ink, 1).BuildGeometry(default);
            var box = glyph.Bounds;
            double x = 540 + (i - (title.Length - 1) / 2d) * spacing;
            dc.PushTransform(new TranslateTransform(x - box.X - box.Width / 2, centerY - box.Y - box.Height / 2));
            dc.DrawGeometry(ink, edge, glyph);
            dc.Pop();
        }
    }
}
