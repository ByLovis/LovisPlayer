using System.Windows.Media.Imaging;

namespace LovisPlayer.Desktop;

public partial class MainWindow
{
    // History IDs distinguish two visits to the same route, including different selected
    // seasons and scroll offsets. We keep only completed pages, never dialogs or errors.
    private sealed record PageKey(long Id, EmbyClient? Client, double PosterWidth, bool HideWatched, long Expires);
    private sealed record StoredPage(PageKey Key, PageContent Content, CancellationTokenSource Lifetime, Image[] Artwork,
        (LibrarySource Source, string Path, IReadOnlyList<LibraryEntry> Items)? Directory);

    internal sealed class PageContent : StackPanel
    {
        private WeakReference<UIElement>? _lastFocus;
        public FrameworkElement? Spotlight { get; set; }
        public Action? ReflowSpotlight { get; set; }
        public bool ProgressOutdated { get; set; }
        public Action<WatchEdit, bool>? EpisodeWatchChanged { get; set; }
        public string? FeaturedId { get; set; }
        public DateOnly? FeaturedDay { get; set; }
        public bool NeedsNewRecommendations => FeaturedDay is { } day && day != DateOnly.FromDateTime(DateTime.Today);
        public ImageSource? PreviousCover { get; set; }
        public DetailSelection PlaybackSelection { get; set; }
        public string? VersionId => PlaybackSelection.VersionId;
        public (string? Season, HorizontalShelf Shelf)? Episodes { get; set; }
        public (string? Season, double Index)? RestoreEpisodes { get; private set; }

        public void RetainSelection(PageContent visible)
        {
            FeaturedId = visible.FeaturedId;
            if (visible.Spotlight is HeroBox { Child: FeaturedCarousel carousel })
                PreviousCover = carousel.CurrentCover;
            PlaybackSelection = visible.PlaybackSelection;
            if (visible.Episodes is { } row)
                RestoreEpisodes = (row.Season, row.Shelf.LeadingIndex);
        }

        protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
        {
            base.OnGotKeyboardFocus(e);
            if (e.NewFocus is UIElement control && control.Focusable) _lastFocus = new(control);
        }

        internal bool CanRestoreFocus(UIElement control, MainWindow host)
        {
            if (!control.IsEnabled || !control.IsVisible || !IsAncestorOf(control) ||
                control.RenderSize.Width < 1 || control.RenderSize.Height < 1) return false;
            // IsVisible is still true for clipped content. Focusing a scrolled-out
            // control asks WPF to bring it into view and discards the restored offset.
            for (var node = VisualTreeHelper.GetParent(control); node != null; node = VisualTreeHelper.GetParent(node))
            {
                if (node is not ScrollViewer view) continue;
                var bounds = control.TransformToAncestor(view).TransformBounds(new Rect(control.RenderSize));
                double top = view == host.Scroller && Grid.GetRow(view) == 0 ? host.ChromeHeader.ActualHeight : 0;
                if (bounds.Top < top - .5 || bounds.Left < -.5 ||
                    bounds.Bottom > view.ActualHeight + .5 || bounds.Right > view.ActualWidth + .5) return false;
                if (view == host.Scroller) return true;
            }
            return false;
        }

        public void RestoreFocus(MainWindow host)
        {
            if (_lastFocus?.TryGetTarget(out var control) == true && CanRestoreFocus(control, host)) control.Focus();
        }
    }

    internal PageContent Page { get; private set; } = new();
    internal double PageGutter => _compact ? 24 : 32;
    private Thickness PageInset => new(PageGutter, 4, PageGutter, 40);

    private void AddSpotlight(FrameworkElement stage)
    {
        Page.Children.Add(stage);
        Page.Spotlight = stage;
        AlignPage(Page);
        if (Scroller.Content == Page) UpdateHeader();
    }

    private void AlignPage(PageContent panel)
    {
        var inset = PageInset;
        inset.Left += ContentInset;
        panel.RenderTransform = _contentSlide;
        panel.Margin = inset;
        if (panel.Spotlight is not { } stage) return;
        stage.Margin = new(-panel.Margin.Left, -panel.Margin.Top, -panel.Margin.Right, -12);
        stage.RenderTransform = _counterSlide;
        // Keep the cover crop, line breaks and vertical shelf positions stable as
        // the foreground slides. A real window resize can still change all three.
        if (stage is HeroBox hero)
        {
            hero.Rail = ExpandedInset;
            if (hero.Child is FeaturedCarousel carousel) carousel.AlignControls();
        }
        panel.ReflowSpotlight?.Invoke();
    }

    private void UpdateHeader(bool anticipating = false)
    {
        bool immersive = anticipating || Scroller.Content is PageContent { Spotlight: not null };
        Grid.SetRow(Scroller, immersive ? 0 : 1);
        Grid.SetRowSpan(Scroller, immersive ? 2 : 1);
        // The controls float over immersive pages. A page-wide fill also used to
        // cover the top of the poster and the copy as they scrolled under the header.
        LibraryBackdrop.Visibility = immersive ? Visibility.Collapsed : Visibility.Visible;
        Breadcrumb.Visibility = immersive ? Visibility.Collapsed : Visibility.Visible;
        Optics.Refresh();
    }

    private const long PixelBudget = 80L * 1024 * 1024;
    private readonly List<StoredPage> _recent = [];
    private readonly DispatcherTimer _pageExpiry = new(DispatcherPriority.ContextIdle) { Interval = TimeSpan.FromSeconds(12) };
    private PageKey? _visiblePage;

    private void MarkCurrentPage(Route route)
    {
        if (route.Kind is Section.Detail or Section.Search or Section.Gallery or Section.Favorites or Section.Folder ||
            (route.Kind == Section.Home && Emby != null))
        {
            _visiblePage = new(_history.CurrentId, Emby, Options.PosterWidth, Options.HideWatched,
                Environment.TickCount64 + (route.Kind == Section.Folder ? 60_000 : 150_000));
            if (Page.ProgressOutdated) ScheduleProgressRefresh();
        }
    }

    private static void Retire(CancellationTokenSource lifetime)
    {
        lifetime.Cancel();
        lifetime.Dispose();
    }

    // Progress changes don't invalidate account identity, artwork, sort order or scroll
    // position. Show cached content immediately and refresh only a page the user visits.
    internal void MarkProgressOutdated()
    {
        Page.ProgressOutdated = true;
        foreach (var entry in _recent) entry.Content.ProgressOutdated = true;
    }

    private void InvalidatePages()
    {
        _visiblePage = null;
        foreach (var entry in _recent) Retire(entry.Lifetime);
        _recent.Clear();
        _pageExpiry.Stop();
    }

    private bool CanResume(PageKey key) =>
        ReferenceEquals(key.Client, Emby) && key.Expires > Environment.TickCount64 &&
        key.PosterWidth == Options.PosterWidth && key.HideWatched == Options.HideWatched &&
        _history.Contains(key.Id);

    private static Image[] ImagesIn(DependencyObject page)
    {
        var images = new List<Image>();
        void Collect(DependencyObject parent)
        {
            if (parent is Image image) images.Add(image);
            else
            {
                int count = VisualTreeHelper.GetChildrenCount(parent);
                for (int i = 0; i < count; i++) Collect(VisualTreeHelper.GetChild(parent, i));
            }
        }
        Collect(page);
        return images.ToArray();
    }

    private void TrimPages()
    {
        // Decoded images can remain alive through controls even after leaving the art LRU.
        // Include late image downloads and count shared bitmaps only once. Evict complete
        // pages instead of blanking image controls that no longer have a Loaded handler.
        var seen = new HashSet<BitmapSource>(ReferenceEqualityComparer.Instance);
        long cost = 0;
        for (int i = _recent.Count - 1; i >= 0; i--)
        {
            var entry = _recent[i];
            if (_recent.Count - i <= 3 && CanResume(entry.Key))
            {
                foreach (var image in entry.Artwork)
                    if (image.Source is BitmapSource picture && seen.Add(picture))
                        cost += ArtCache.PixelBytes(picture);
                if (cost <= PixelBudget) continue;
            }
            Retire(entry.Lifetime);
            _recent.RemoveAt(i);
        }
        if (_recent.Count == 0) _pageExpiry.Stop();
        else if (!_pageExpiry.IsEnabled) _pageExpiry.Start();
    }

    private bool SwitchPage(bool refresh, bool keepVisible)
    {
        FinishSidebarMotion();
        // Only the active page may prepare playback. Unmounted posters release
        // their individual image readers independently of the page lifetime.
        _opening?.Cancel();
        StoredPage? target = null;
        for (int i = _recent.Count - 1; i >= 0; i--)
        {
            var entry = _recent[i];
            if (!CanResume(entry.Key) || entry.Content.NeedsNewRecommendations) Retire(entry.Lifetime);
            else if (entry.Key.Id != _history.CurrentId) continue;
            else if (refresh) Retire(entry.Lifetime);
            else target = entry;
            _recent.RemoveAt(i);
        }
        if (_visiblePage is { } previous && previous.Id != _history.CurrentId &&
            CanResume(previous) && Page.Children.Count > 0)
        {
            _recent.Add(new(previous, Page, _page, ImagesIn(Page), _directory));
        }
        else if (!keepVisible) Retire(_page);
        TrimPages();
        _visiblePage = target?.Key;
        _page = target?.Lifetime ?? new();
        Page = target?.Content ?? new();
        AlignPage(Page);
        if (target != null) _directory = target.Directory;
        if (!keepVisible)
        {
            Scroller.Content = Page;
            UpdateHeader(anticipating: target == null && Current.Kind is (Section.Detail or Section.Home));
        }
        if (target != null && IsActive && !SearchField.IsKeyboardFocusWithin)
        {
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (!_closed && IsActive && Page == target.Content && !SearchField.IsKeyboardFocusWithin)
                    target.Content.RestoreFocus(this);
            }, DispatcherPriority.Loaded);
        }
        return target != null;
    }
}
