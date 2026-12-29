using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;

namespace LovisPlayer.Desktop;

public partial class MainWindow : Window
{
    internal GlassScene Optics { get; }
    private readonly PlayerServices _app;
    private readonly DisplayWatcher _display;
    private readonly WindowBounds _bounds;
    private readonly NavigationHistory _history = new();
    private readonly DispatcherTimer _noticeTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(460) };
    private CancellationTokenSource _page = new();
    private IReadOnlyList<MediaItem> _views = [];
    private bool _compact;
    private bool _sidebarCollapsed;
    private bool _updatingSearch;
    private bool _closed;
    private bool _started;
    private Route Current => _history.Current;
    private PlayerSettings Options => _app.Settings;
    private EmbyClient? Emby => _app.Emby;
    private CancellationToken PageToken => _page.Token;

    internal MainWindow(PlayerServices app)
    {
        _app = app;
        Optics = new GlassScene(this);
        LiquidGlass.Configure(this, app.Settings.Appearance);
        InitializeComponent();
        _bounds = new(this);
        SourceInitialized += (_, _) => _bounds.Attach(new WindowInteropHelper(this).Handle);
        PageLight.Attach(this);
        // The floating title strip is a sibling of the viewport. Continue the same
        // wheel gesture even when the pointer crosses the draggable space.
        ChromeHeader.MouseWheel += (_, e) => Scroller.ForwardWheel(e);
        _display = new(this);
        Width = Math.Min(Width, Math.Max(MinWidth, SystemParameters.WorkArea.Width * .93));
        Height = Math.Min(Height, Math.Max(MinHeight, SystemParameters.WorkArea.Height * .94));
        _app.Notification += Toast;
        _noticeTimer.Tick += (_, _) => { _noticeTimer.Stop(); Notice.Visibility = Visibility.Collapsed; };
        _searchTimer.Tick += (_, _) => SearchNow();
        DataObject.AddPastingHandler(SearchField, SearchPaste);
        _pageExpiry.Tick += (_, _) => TrimPages();
        SizeChanged += (_, _) => { FinishSidebarMotion(); Adapt(); Optics.Refresh(); };
        IsVisibleChanged += (_, _) => { if (!IsVisible) FinishSidebarMotion(); };
        Deactivated += (_, _) => FinishSidebarMotion();
        PreviewMouseDown += (_, _) => ClaimVisiblePage();
        PreviewMouseLeftButtonDown += GuardSidebarDoubleClick;
        PreviewMouseWheel += (_, _) => ClaimVisiblePage();
        PreviewKeyDown += (_, _) => ClaimVisiblePage();
        PreviewTouchDown += (_, _) => ClaimVisiblePage();
        AddHandler(Selector.SelectionChangedEvent, new SelectionChangedEventHandler((_, _) => ClaimVisiblePage()), true);
        Scroller.ScrollChanged += (_, e) =>
        {
            if (e.OriginalSource == Scroller && e.VerticalChange != 0)
            {
                PulseScrollBar();
                Optics.Scroll();
            }
        };
        StateChanged += (_, _) =>
        {
            FinishSidebarMotion();
            bool maximized = WindowState == WindowState.Maximized;
            System.Windows.Automation.AutomationProperties.SetName(MaximizeButton, maximized ? "还原" : "最大化");
            MaximizeButton.Content = maximized ? "\uE923" : "\uE922";
        };
        Loaded += (_, _) =>
        {
            if (_started) return;
            Adapt();
            _started = true;
            Navigate(Route.Home);
            if (_app.Store.LoadWarning != null) Toast(_app.Store.LoadWarning);
            if (Options.AutoCheckUpdates) _ = CheckAfterStartupAsync();
        };
        Closing += CloseWithPlayers;
        Closed += (_, _) =>
        {
            _cancelRefresh?.Invoke();
            _closed = true;
            ClosePictures();
            _updateRequest?.Cancel();
            _transfer?.Cancel();
            DiscardDownloadedUpdate();
            FinishSidebarMotion();
            _searchTimer.Stop();
            _noticeTimer.Stop();
            InvalidatePages();
            _page.Cancel();
            _page.Dispose();
            _app.Notification -= Toast;
            _app.Save();
        };
        MouseDown += (_, e) =>
        {
            if (_pictures != null)
            {
                if (e.ChangedButton == MouseButton.XButton1) ClosePictures();
                return;
            }
            if (e.ChangedButton == MouseButton.XButton1) Move(-1);
            if (e.ChangedButton == MouseButton.XButton2) Move(1);
        };
    }

    private readonly LoopingRotation _loadingRotation = new();

    // Delayed feedback stays inside the refresh affordance. Never resize the page or
    // keep a compositor animation alive while the media library is hidden.
    private void BusyChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        var indicator = (FrameworkElement)sender;
        var rotation = (RotateTransform)indicator.RenderTransform;
        if (!indicator.IsVisible)
        {
            _loadingRotation.Stop(rotation);
            indicator.BeginAnimation(OpacityProperty, null);
            return;
        }
        var delay = TimeSpan.FromMilliseconds(260);
        indicator.Opacity = 0;
        indicator.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1,
            TimeSpan.FromMilliseconds(SystemParameters.ClientAreaAnimation ? 120 : 0))
        { BeginTime = delay });
        if (SystemParameters.ClientAreaAnimation)
            _loadingRotation.Start(rotation, TimeSpan.FromSeconds(1.05), delay);
    }

    private long _lastRailPulse;

    private void PulseScrollBar()
    {
        // Smooth scrolling raises one ScrollChanged per frame. Keep the rail visible
        // without allocating a replacement animation on every one of those frames.
        long now = Environment.TickCount64;
        if (now - _lastRailPulse < 200 || SystemParameters.HighContrast ||
            Scroller.Template?.FindName("PART_VerticalScrollBar", Scroller) is not ScrollBar rail ||
            rail.IsMouseOver || rail.IsMouseCaptureWithin) return;
        _lastRailPulse = now;
        var pulse = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
        pulse.KeyFrames.Add(new DiscreteDoubleKeyFrame(1, TimeSpan.Zero));
        pulse.KeyFrames.Add(new DiscreteDoubleKeyFrame(1, TimeSpan.FromMilliseconds(800)));
        pulse.KeyFrames.Add(new LinearDoubleKeyFrame(0, TimeSpan.FromMilliseconds(SystemParameters.ClientAreaAnimation ? 1050 : 801)));
        rail.BeginAnimation(OpacityProperty, pulse);
    }

    private void GoHome()
    {
        // Return to the existing carousel only for the same
        // library. After a server switch its old controls belong to a different client.
        if (Current.Kind != Section.Home || Page.NeedsNewRecommendations ||
            Busy.Visibility != Visibility.Visible && !ReferenceEquals(_visiblePage?.Client, Emby))
            Navigate(Route.Home);
        else
        {
            _searchTimer.Stop();
            SearchField.Clear();
            Scroller.StopMotion();
            Scroller.ScrollToTop();
        }
    }

    private void Navigate(Route next, bool replace = false)
    {
        _history.Push(next, Scroller.VerticalOffset, replace);
        _ = RenderAsync();
    }

    private void Move(int delta)
    {
        if (delta < 0 && !_history.CanBack || delta > 0 && !_history.CanForward) return;
        _history.Move(delta, Scroller.VerticalOffset);
        _ = RenderAsync(_history.Offset);
    }

    private void Refresh()
    {
        ClaimVisiblePage();
        _directory = null;
        _ = RenderAsync(Scroller.VerticalOffset, forceRefresh: true);
    }

    private async Task RenderAsync(double restoreOffset = 0, bool forceRefresh = false, bool keepVisible = false)
    {
        ClosePictures();
        _cancelRefresh?.Invoke();
        keepVisible &= Scroller.Content == Page && Busy.Visibility != Visibility.Visible && Page.Children.Count > 0;
        var previous = keepVisible ? _page : null;
        var previousKey = _visiblePage;
        var visible = keepVisible ? Page : null;
        var directory = _directory;
        _display.Clear();
        bool restored = SwitchPage(forceRefresh, keepVisible);
        var token = PageToken;
        var route = Current;
        // While a post-playback refresh is staged, actions still belong to the visible
        // tree. Restore its ownership synchronously, before the action reads PageToken.
        void KeepPrevious()
        {
            if (previous == null || visible == null || token.IsCancellationRequested) return;
            _cancelRefresh = null;
            var obsolete = _page;
            _page = previous;
            previous = null;
            Page = visible;
            _visiblePage = previousKey;
            _directory = directory;
            Busy.Visibility = Visibility.Collapsed;
            Retire(obsolete);
        }
        if (visible != null)
        {
            Page.RetainSelection(visible);
            _cancelRefresh = KeepPrevious;
        }
        if (route.Kind != Section.Folder || _directory?.Source != route.Source || _directory?.Path != route.Path) _directory = null;
        Busy.Visibility = restored ? Visibility.Collapsed : Visibility.Visible;
        BackButton.IsEnabled = _history.CanBack;
        NextButton.IsEnabled = _history.CanForward;
        Breadcrumb.Text = route.Title;
        _searchTimer.Stop();
        _updatingSearch = true;
        SearchHint.Text = SearchLocally(route) ? "在当前目录搜索" : "搜索电影、剧集";
        SearchField.Text = route.Kind is Section.Search or Section.Folder ? route.Keyword ?? "" : "";
        _updatingSearch = false;
        BuildNavigation();
        if (!keepVisible) Scroller.ScrollToVerticalOffset(restoreOffset);
        if (restored)
        {
            if (Page.ProgressOutdated) ScheduleProgressRefresh();
            return;
        }
        try
        {
            switch (route.Kind)
            {
                case Section.Home: await HomeAsync(token); break;
                case Section.Detail: await DetailsAsync(route, token); break;
                case Section.Favorites or Section.Search or Section.Gallery: await GalleryAsync(route, token); break;
                case Section.Sources: ShowSources(); break;
                case Section.History: ShowHistory(); break;
                case Section.Folder: await FolderAsync(route, token, forceRefresh); break;
                case Section.Settings: SettingsPage(); break;
                default: ShowSources(); break;
            }
            token.ThrowIfCancellationRequested();
            if (keepVisible)
            {
                _cancelRefresh = null;
                restoreOffset = Scroller.VerticalOffset;
                Scroller.Content = Page;
                UpdateHeader();
                Scroller.ScrollToVerticalOffset(restoreOffset);
            }
            if (restoreOffset > 0)
                await Dispatcher.InvokeAsync(() => { if (!token.IsCancellationRequested) Scroller.ScrollToVerticalOffset(restoreOffset); },
                    DispatcherPriority.Loaded, token);
            token.ThrowIfCancellationRequested();
            if (Page.Spotlight == null) UpdateHeader();
            MarkCurrentPage(route);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            if (_cancelRefresh == KeepPrevious && error is not ServiceException { Unauthorized: true })
            {
                KeepPrevious();
                Toast("暂时无法更新，已保留原页面。");
                return;
            }
            _cancelRefresh = null;
            Scroller.Content = Page;
            Page.Spotlight = null;
            UpdateHeader();
            Page.Children.Clear();
            if (route.Source is { Kind: SourceKind.PikPak } drive &&
                error is ServiceException { Status: System.Net.HttpStatusCode.Unauthorized })
            {
                InvalidatePages();
                Empty("PikPak 需要重新授权", Failure(error), "重新授权", () => AddPikPak(drive), Glyph.Lock);
            }
            else if (error is ServiceException { Unauthorized: true } && Emby != null && route.Kind != Section.Folder)
            {
                InvalidatePages();
                _views = [];
                BuildNavigation();
                Empty("登录需要更新", Failure(error), "重新登录", () => AddEmby(Emby.Server), Glyph.Lock);
            }
            else Empty("暂时无法加载", Failure(error), "重试", Refresh, Glyph.Error);
            if (route.Kind == Section.Home) QuickStart();
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        finally
        {
            if (_cancelRefresh == KeepPrevious) _cancelRefresh = null;
            if (previous != null) Retire(previous);
            if (!token.IsCancellationRequested) Busy.Visibility = Visibility.Collapsed;
        }
    }

    private void BuildNavigation()
    {
        if (MainNav.Children.Count == 0)
        {
            foreach (var command in Sections)
                MainNav.Children.Add(Nav(command.Title, command.Icon,
                    command.Route.Kind == Section.Home ? GoHome : () => Navigate(command.Route)));
            Footer.Children.Add(Nav("设置", Glyph.Settings, () => Navigate(Route.Settings)));
            NavigationGlass.IsVisibleChanged += (_, _) => { if (!NavigationGlass.IsVisible) FinishSelectionMotion(); };
        }

        var active = Current;
        int main = Array.FindIndex(Sections, entry => entry.Route.Kind == active.Kind);
        Button? selected = main >= 0 ? (Button)MainNav.Children[main] :
            active.Kind == Section.Settings ? (Button)Footer.Children[0] : null;
        int count = 0;
        void Add(object? item, string label, string icon, Action open, bool current)
        {
            // Keep the pressed button and its automation peer mounted on page changes.
            var button = count < Libraries.Children.Count ? (Button)Libraries.Children[count] : null;
            if (button == null || !ReferenceEquals(button.Tag, item) || NavLabel(button).Text != label)
            {
                if (button != null) Libraries.Children.RemoveAt(count);
                button = Nav(label, icon, open);
                button.Tag = item;
                Libraries.Children.Insert(count, button);
            }
            if (current) selected = button;
            count++;
        }
        foreach (var view in _views)
        {
            var glyph = view.CollectionType switch { "movies" => Glyph.Film, "tvshows" => Glyph.Series, _ => Glyph.Folder };
            Add(view, view.Name, glyph, () => OpenView(view), active.Query?.Parent == view.Id);
        }
        foreach (var source in Options.Sources.Where(s => s.Kind != SourceKind.Emby))
            Add(source, source.Name, SourceIcon(source.Kind), () => Navigate(Route.Folder(source)), active.Source == source);
        if (Emby == null && Options.Sources.Count == 0 && active.Kind != Section.Home)
            Add(null, "连接 Emby", Glyph.Internet, () => AddEmby(), false);
        if (count < Libraries.Children.Count) Libraries.Children.RemoveRange(count, Libraries.Children.Count - count);
        HighlightSection(selected);
    }

    private void AddLibraryClick(object sender, RoutedEventArgs e) => ChooseSource();

    private Button Nav(string label, string icon, Action action)
    {
        var dock = new DockPanel { ClipToBounds = true };
        var symbol = Icon(icon, 18, "Body");
        symbol.Width = 18;
        dock.Children.Add(symbol);
        dock.Children.Add(new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center }.Space(left: 12));
        var button = Btn(label, action, "Quiet");
        button.Content = dock;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.FontSize = 15;
        button.Height = 44;
        button.Margin = new(0, 2, 0, 2);
        // 48 DIP at the narrow endpoint. Both states use the same icon centre.
        button.Padding = new(15, 0, 10, 0);
        FitNavButton(button);
        return button;
    }

    private void OpenView(MediaItem item)
    {
        string types = item.CollectionType switch { "movies" => "Movie,BoxSet", "tvshows" => "Series", _ => "Movie,Series,Video,BoxSet" };
        Navigate(Route.Gallery(item.Name, new(Parent: item.Id, Types: types)));
    }

    private void Toast(string text)
    {
        if (_closed) return;
        NoticeLabel.Text = text;
        Notice.Visibility = Visibility.Visible;
        _noticeTimer.Stop();
        _noticeTimer.Start();
    }

    private async Task GuardAsync(Func<Task> task)
    {
        var token = PageToken;
        try { await task(); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (OperationCanceledException) { Toast("连接超时，请检查网络后重试。"); }
        catch (Exception e) { Toast(Failure(e)); }
    }

    private static bool SearchLocally(Route route) => route.Kind == Section.Folder;

    private void SearchPaste(object sender, DataObjectPastingEventArgs e)
    {
        // Intercept before the search box truncates a signed URL to 150 characters.
        // Only an explicit paste reads the clipboard. Playback still requires confirmation.
        if (e.SourceDataObject.GetData(DataFormats.UnicodeText) is not string text ||
            !text.Contains("://", StringComparison.Ordinal)) return;
        e.CancelCommand();
        _searchTimer.Stop();
        Dispatcher.InvokeAsync(() =>
        {
            if (!_closed && !_shutdownRequested && _player == null) OpenUrl(text.Trim());
        });
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        bool empty = string.IsNullOrWhiteSpace(SearchField.Text);
        // A space still has a caret advance. Never paint a placeholder over typed text.
        bool showHint = SearchField.Text.Length == 0;
        SearchHint.Visibility = SearchShortcut.Visibility = showHint ? Visibility.Visible : Visibility.Collapsed;
        ClearSearch.Visibility = showHint ? Visibility.Collapsed : Visibility.Visible;
        // Accessibility clients can set the field without moving the keyboard focus.
        // Only ignore text restored by navigation or changed during teardown.
        if (_updatingSearch || _closed) return;
        ClaimVisiblePage();
        _searchTimer.Stop();
        if (empty && Current.Kind == Section.Search) { if (_history.CanBack) Move(-1); else Navigate(Route.Home); }
        else if (!empty || SearchLocally(Current)) _searchTimer.Start();
    }

    private void SearchNow(bool submit = false)
    {
        _searchTimer.Stop();
        string query = SearchField.Text.Trim();
        // Never forward links typed into the search field to a media server.
        if (query.Contains("://", StringComparison.Ordinal))
        {
            if (!submit) return;
            _updatingSearch = true;
            SearchField.Text = Current.Kind is Section.Search or Section.Folder ? Current.Keyword ?? "" : "";
            _updatingSearch = false;
            OpenUrl(query);
            return;
        }
        int caret = SearchField.CaretIndex;
        if (SearchLocally(Current)) Navigate(Current with { Keyword = query, PageIndex = 0 }, true);
        else if (query.Length > 0 && Emby != null) Navigate(Route.Search(query), Current.Kind == Section.Search);
        else if (Emby == null && query.Length > 0) Toast("请先连接 Emby，或在文件目录内搜索。");
        SearchField.CaretIndex = Math.Min(caret, SearchField.Text.Length);
    }

    private void SearchKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { SearchNow(submit: true); e.Handled = true; }
        if (e.Key == Key.Escape) { SearchField.Clear(); Keyboard.ClearFocus(); e.Handled = true; }
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Handled || _player != null || Sheet.OwnsInput(this, e)) return;
        if (_pictures != null) { _pictures.HandleKey(e); return; }
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.B: if (!e.IsRepeat) ToggleSidebar(); break;
                case Key.K or Key.F: SearchField.Focus(); SearchField.SelectAll(); break;
                case Key.O: PickFiles(); break;
                case Key.L or Key.U: if (!e.IsRepeat) OpenUrl(); break;
                case Key.OemComma: Navigate(Route.Settings); break;
                default: return;
            }
        }
        else if (e.Key == Key.F5) Refresh();
        else if (e.Key == Key.System && e.SystemKey is Key.Left or Key.Right) Move(e.SystemKey == Key.Left ? -1 : 1);
        else if (Keyboard.FocusedElement is not TextBoxBase && e.Key is Key.Back or Key.Escape) Move(-1);
        else return;
        e.Handled = true;
    }

    private void OnTitleDown(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled || e.ChangedButton != MouseButton.Left) return;
        if (e.ClickCount >= 2) ToggleMax();
        else if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void FocusSearch(object sender, MouseButtonEventArgs e) { SearchField.Focus(); e.Handled = true; }
    private void ClearClick(object sender, RoutedEventArgs e)
    {
        if (IsActive) SearchField.Focus();
        SearchField.Clear();
    }
    private void MinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaximizeClick(object sender, RoutedEventArgs e) => ToggleMax();
    private void ToggleMax() => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void CloseClick(object sender, RoutedEventArgs e) => Close();
    private void BackClick(object sender, RoutedEventArgs e) => Move(-1);
    private void ForwardClick(object sender, RoutedEventArgs e) => Move(1);
    private void RefreshClick(object sender, RoutedEventArgs e) => Refresh();
    private void OpenClick(object sender, RoutedEventArgs e) => PickFiles();
    private void OpenLinkClick(object sender, RoutedEventArgs e) => OpenUrl();
}
