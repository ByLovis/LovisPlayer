using System.Windows;
using System.Windows.Media.Imaging;

namespace LovisPlayer.UiTests;

/// <summary>Read a single original contact sheet into nine distinct responses from the
/// mock library. Only the test assembly carries this image. Nothing reaches the network.</summary>
internal sealed class FixtureStills
{
    private readonly byte[][] _stills = new byte[9][];
    private static readonly int[] EpisodeFrames = [3, 2, 0, 7, 5, 1, 8, 6];

    internal FixtureStills()
    {
        Application.Current.Dispatcher.VerifyAccess();
        using var stream = typeof(FixtureStills).Assembly.GetManifestResourceStream("Observatory.png")
            ?? throw new InvalidDataException("Missing offline contact sheet.");
        var chart = BitmapFrame.Create(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
        int width = chart.PixelWidth / 3, height = chart.PixelHeight / 3;
        for (int i = 0; i < _stills.Length; i++)
        {
            var cell = new Int32Rect(i % 3 * width + 4, i / 3 * height + 4, width - 8, height - 8);
            var image = new CroppedBitmap(chart, cell);
            var encoder = new JpegBitmapEncoder { QualityLevel = 94 };
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var buffer = new MemoryStream();
            encoder.Save(buffer);
            _stills[i] = buffer.ToArray();
        }
    }

    internal byte[] Episode(int number) => _stills[EpisodeFrames[number - 1]];

    internal byte[]? Response(string path)
    {
        if (path.Split('/') is not ["", "emby", "Items", var item, "Images", var kind, ..] ||
            item.Split('-') is not [var type, var key] || !int.TryParse(key, out int n) || n <= 0)
            return null;
        // Keep the large original panorama at native resolution for the lead film.
        if (kind == "Backdrop")
            return (type, n) switch
            {
                ("Movie", 1) => null,
                ("Movie", 2) => _stills[2],
                ("Episode" or "Season" or "Series", 1) => _stills[8],
                _ => _stills[(n - 1) % _stills.Length]
            };
        return type switch
        {
            "Episode" when n <= EpisodeFrames.Length => Episode(n),
            "Movie" => _stills[(n + 2) % _stills.Length],
            "Series" or "Season" => _stills[n % _stills.Length],
            _ => null
        };
    }
}
