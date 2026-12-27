using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LovisPlayer.Desktop.Controls;
using LovisPlayer.Desktop.Services;

namespace LovisPlayer.UiTests;

/// <summary>Exercise the real WPF decoder, shared requests and disk cache without using a network.</summary>
internal static class ArtworkTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(12);

    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("LovisPlayer-artwork-");
        try
        {
            var portrait = Png(80, 120, 0xFF196D81);
            var landscape = Png(80, 40, 0xFFD29849);
            await RemountAsync(Path.Combine(root.FullName, "remount"), portrait);
            await SharedAsync(Path.Combine(root.FullName, "shared"), portrait);
            await AbandonedAsync(Path.Combine(root.FullName, "abandoned"), portrait, landscape);
            await ClearAsync(Path.Combine(root.FullName, "clear-first"), portrait, landscape, oldFinishesFirst: true);
            await ClearAsync(Path.Combine(root.FullName, "clear-last"), portrait, landscape, oldFinishesFirst: false);
            await LockedClearAsync(Path.Combine(root.FullName, "locked-clear"), portrait, landscape, reopen: false);
            await LockedClearAsync(Path.Combine(root.FullName, "locked-reopen"), portrait, landscape, reopen: true);
            await DiskAsync(Path.Combine(root.FullName, "disk"), portrait, landscape);
            await FailuresAsync(Path.Combine(root.FullName, "failures"), portrait);
            Console.WriteLine("PASS  Artwork coalescing, cancellation, clear races, disk reload, repair and fallback.");
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task RemountAsync(string folder, byte[] data)
    {
        using var cache = new ArtCache(folder);
        using var transfer = new HeldImage(data);
        var image = Poster.Cover();
        var window = new Window
        {
            Content = image,
            Width = 450,
            Height = 300,
            Left = -25000,
            Top = -25000,
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        try
        {
            Poster.WhenNearViewport(image, transfer.Art, cache, CancellationToken.None);
            window.Show();
            CancellationToken first = await transfer.Started;
            var abandoned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = first.Register(() => abandoned.TrySetResult());
            window.Content = null;
            await abandoned.Task.WaitAsync(Timeout);
            Check(!image.IsLoaded && image.Source == null, "Unmount did not release an off-screen image reader.");
            window.Content = image;
            async Task UntilAsync(Func<bool> condition)
            {
                for (int i = 0; i < 300 && !condition(); i++) await Task.Delay(15);
                Check(condition(), "A remounted poster did not rejoin the artwork queue.");
            }
            await UntilAsync(() => transfer.Calls == 2);
            transfer.Release();
            await UntilAsync(() => image.Source != null);
            CheckImage(image.Source as BitmapSource, 60);

            int play = 0, detail = 0;
            var tile = Poster.Create(new Tile("海报", "副标题", null, () => detail++, Badge: "4K HDR", Play: () => play++),
                cache, CancellationToken.None);
            window.Content = tile;
            window.UpdateLayout();
            Check(tile.ToolTip == null && !Program.Descendants<FrameworkElement>(tile).Any(e => e.ToolTip != null),
                "A poster still displays a redundant hover popup.");
            var help = AutomationProperties.GetHelpText(tile);
            Check(AutomationProperties.GetName(tile) == "海报" && help.Contains("副标题") && help.Contains("4K HDR"),
                "Removing poster popups dropped accessible metadata.");
            var quick = Program.Descendants<Button>(tile).Single(b => AutomationProperties.GetName(b) == "播放 海报");
            quick.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(play == 1 && detail == 0, "Quick play also opened the detail page.");
            tile.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(play == 1 && detail == 1, "The poster lost its normal detail action.");
        }
        finally { window.Close(); }
    }

    private static async Task SharedAsync(string folder, byte[] data)
    {
        using var cache = new ArtCache(folder);
        using var load = new HeldImage(data);
        using var first = new CancellationTokenSource();
        var owner = Get(cache, load.Art, first.Token);
        var lifetime = await load.Started;
        var readers = Enumerable.Range(0, 12).Select(_ => Get(cache, load.Art)).ToArray();
        first.Cancel();
        await ExpectCanceledAsync(owner);
        Check(!lifetime.IsCancellationRequested, "Canceling one view canceled another view's image.");

        load.Release();
        var images = await Task.WhenAll(readers);
        CheckImage(images[0], 60);
        Check(load.Calls == 1 && images.All(item => ReferenceEquals(item, images[0])),
            "Matching poster requests did not share one download and decode.");
        Check(ReferenceEquals(await Get(cache, load.Art), images[0]), "The memory cache missed a warm poster.");
        await ExpectCanceledAsync(Get(cache, load.Art, new CancellationToken(true)));
        Check(ArtFiles(folder).Count() == 1, "Unexpected files after the shared transfer.");
    }

    private static async Task AbandonedAsync(string folder, byte[] old, byte[] fresh)
    {
        using var cache = new ArtCache(folder);
        using var load = new HeldImage(old);
        using var a = new CancellationTokenSource();
        using var b = new CancellationTokenSource();
        var first = Get(cache, load.Art, a.Token);
        var second = Get(cache, load.Art, b.Token);
        var lifetime = await load.Started;
        a.Cancel();
        b.Cancel();
        await ExpectCanceledAsync(first);
        await ExpectCanceledAsync(second);
        Check(lifetime.IsCancellationRequested, "The last reader left its transfer running.");

        // The abandoned source has not returned yet. A new view must be able to start immediately.
        var replacement = await Get(cache, Image(fresh));
        CheckImage(replacement, 20);
        load.Release();
        Check(ReferenceEquals(replacement, await Get(cache, Image(old))), "An abandoned image displaced its replacement.");
    }

    private static async Task ClearAsync(string folder, byte[] old, byte[] fresh, bool oldFinishesFirst)
    {
        using var cache = new ArtCache(folder);
        CheckImage(await Get(cache, Image(old) with { Key = "warm" }), 60);
        using var stale = new HeldImage(old);
        var previous = Get(cache, stale.Art);
        var lifetime = await stale.Started;
        var clearing = cache.ClearAsync();
        using var current = new HeldImage(fresh);
        var pending = Get(cache, current.Art);
        await clearing.WaitAsync(Timeout);
        await current.Started;
        Check(lifetime.IsCancellationRequested && !ArtFiles(folder).Any(),
            "Clear did not invalidate pending work and remove the previous disk entry.");

        async Task FinishOldAsync()
        {
            stale.Release();
            Check(await previous == null, "A loader that ignored cancellation returned an obsolete image after clear.");
        }

        // Completing the old task first checks ownership of the new pending request. Completing
        // it last checks that a late result cannot replace the new image in memory or on disk.
        if (oldFinishesFirst) await FinishOldAsync();
        var joined = Get(cache, current.Art);
        current.Release();
        var result = await pending;
        CheckImage(result, 20);
        Check(current.Calls == 1 && ReferenceEquals(result, await joined), "Clearing detached the new shared request.");
        if (!oldFinishesFirst) await FinishOldAsync();
        Check(ReferenceEquals(result, await Get(cache, Image(old))), "The stale image returned to memory.");
        using var reopened = new ArtCache(folder);
        CheckImage(await Get(reopened, Image(old)), 20);
        CheckImage(await Get(cache, Image(fresh) with { Key = "warm" }), 20);
    }

    private static async Task LockedClearAsync(string folder, byte[] old, byte[] fresh, bool reopen)
    {
        using var original = new ArtCache(folder);
        CheckImage(await Get(original, Image(old)), 60);
        string oldFile = ArtFiles(folder).Single();
        // A reader without FileShare.Delete can keep yesterday's bytes on disk beyond both
        // ClearAsync and application shutdown. No request may consume them after the clear.
        using (File.Open(oldFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await original.ClearAsync().WaitAsync(Timeout);
            if (reopen) original.Dispose();
        }

        // Reopen before any fresh write. An earlier request in the original instance could
        // otherwise hide a missing on-disk invalidation by replacing the obsolete file.
        using var restarted = reopen ? new ArtCache(folder) : null;
        var image = await Get(restarted ?? original, Image(fresh));
        Check(image?.PixelHeight == 20, reopen
            ? "Reopening the cache resurrected the locked image after clear."
            : "The running cache resurrected the locked image after clear.");
        using var verify = new ArtCache(folder);
        CheckImage(await Get(verify, Image(old)), 20);
    }

    private static IEnumerable<string> ArtFiles(string folder) =>
        Directory.EnumerateFiles(folder, "*.art*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".art", StringComparison.Ordinal) ||
                Path.GetFileName(path).Contains(".art.", StringComparison.Ordinal));

    private static async Task DiskAsync(string folder, byte[] old, byte[] fresh)
    {
        using (var cache = new ArtCache(folder)) CheckImage(await Get(cache, Image(old)), 60);
        string file = ArtFiles(folder).Single();
        int calls = 0;
        var source = new Artwork("poster", 40, _ =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(fresh);
        });

        using (var reopened = new ArtCache(folder)) CheckImage(await Get(reopened, source), 60);
        Check(calls == 0, "Reopening an intact disk entry fetched the source.");

        await File.WriteAllBytesAsync(file, [0, 1, 2, 3]);
        using (var repair = new ArtCache(folder)) CheckImage(await Get(repair, source), 20);
        Check(calls == 1 && (await File.ReadAllBytesAsync(file)).SequenceEqual(fresh), "Corrupt artwork was not repaired.");
        using (var reopened = new ArtCache(folder)) CheckImage(await Get(reopened, source), 20);
        Check(calls == 1, "Repaired artwork was downloaded a second time.");

        // Windows sharing violations should leave the usable decoded image in memory and no temp file.
        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (var locked = new ArtCache(folder))
        {
            var result = await Get(locked, Image(old));
            CheckImage(result, 60);
            Check(ReferenceEquals(await Get(locked, source), result), "A failed disk write discarded the decoded image.");
        }
        Check(ArtFiles(folder).Count() == 1, "A failed disk write leaked a temporary file.");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-32));
        using var expired = new ArtCache(folder);
        CheckImage(await Get(expired, Image(old)), 60);
    }

    private static async Task FailuresAsync(string folder, byte[] valid)
    {
        using var cache = new ArtCache(folder);
        var unavailable = new Artwork("poster", 40, _ => throw new IOException("Synthetic source failure"));
        Check(await Get(cache, unavailable) == null, "A failed source did not fall back to a placeholder.");
        Check(await Get(cache, Image([])) == null, "An empty response was accepted.");
        Check(await Get(cache, Image([1, 2, 3])) == null, "An unreadable image was accepted.");
        Check(!ArtFiles(folder).Any(), "An invalid source was cached.");
        CheckImage(await Get(cache, Image(valid)), 60);

        await cache.ClearAsync().WaitAsync(Timeout);
        using var load = new HeldImage(valid);
        var pending = Get(cache, load.Art);
        var lifetime = await load.Started;
        cache.Dispose();
        load.Release();
        Check(lifetime.IsCancellationRequested && await pending == null && await Get(cache, Image(valid)) == null,
            "A disposed cache returned an image.");
        Check(!ArtFiles(folder).Any(), "A disposed cache wrote a file.");
    }

    private static Task<BitmapSource?> Get(ArtCache cache, Artwork art, CancellationToken ct = default) =>
        cache.GetAsync(art, ct).WaitAsync(Timeout);

    private static async Task ExpectCanceledAsync(Task task)
    {
        try { await task; }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("The canceled poster request completed normally.");
    }

    private static Artwork Image(byte[] data) => new("poster", 40, _ => Task.FromResult(data));

    private static void CheckImage(BitmapSource? item, int height) =>
        Check(item is { IsFrozen: true, PixelWidth: 40 } && item.PixelHeight == height,
            $"Expected a frozen 40×{height} image, got {item?.PixelWidth}×{item?.PixelHeight}.");

    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
    }

    private static byte[] Png(int width, int height, uint color)
    {
        var pixels = Enumerable.Repeat(unchecked((int)color), width * height).ToArray();
        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    private sealed class HeldImage(byte[] data) : IDisposable
    {
        private readonly TaskCompletionSource<CancellationToken> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);
        internal Task<CancellationToken> Started => _started.Task.WaitAsync(Timeout);
        internal Artwork Art => new("poster", 40, async token =>
        {
            Interlocked.Increment(ref _calls);
            _started.TrySetResult(token);
            // Deliberately non-cooperative to exercise late completion after invalidation.
            await _release.Task.ConfigureAwait(false);
            return data;
        });

        internal void Release() => _release.TrySetResult();
        public void Dispose() => Release();
    }
}
