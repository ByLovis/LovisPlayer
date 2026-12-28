namespace LovisPlayer.Desktop;

public partial class MainWindow
{
    private const int FilesPerPage = 60;

    private void PickFiles()
    {
        if (MediaPicker.Files(this) is { } files) OpenPaths(files);
    }

    private void OpenUrl() => OpenUrl("");

    private void OpenUrl(string initial)
    {
        if (MediaPicker.Stream(this, Options.KeepHistory, initial: initial) is { } link)
            OpenPaths([link.Address], rememberStream: link.Remember);
    }

    internal void ReceiveLaunch(string[] paths)
    {
        if (_closed || _shutdownRequested) return;
        var modal = Application.Current.Windows.OfType<Sheet>().LastOrDefault(w => w.IsVisible);
        Window target = modal ?? (Window?)_player ?? this;
        if (target.WindowState == WindowState.Minimized) target.WindowState = WindowState.Normal;
        target.Activate();
        if (paths.Length == 0) return;

        // A second launch must never dismiss an account editor or discard its unsaved input.
        if (modal != null || _player is { IsClosing: true })
        {
            target.Closed += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Background, () => ReceiveLaunch(paths));
            return;
        }
        OpenPaths(paths);
    }

    internal void OpenPaths(IEnumerable<string> paths, bool rememberStream = false)
    {
        ClosePictures();
        if (_player != null) { _player.OpenAdditional(paths, rememberStream: rememberStream); return; }
        StartWhenReady(async ct =>
        {
            var request = await OpenRequest.ParseAsync(paths, ct, rememberStream);
            ct.ThrowIfCancellationRequested();
            if (request.Folder != null) AddFolder(preset: request.Folder);
            else if (request.Playlist != null) AddLocation(SourceKind.Playlist, preset: request.Playlist);
            else if (request.Items.Count != 0) PlayQueue(request.Items, 0);
            else throw new ArgumentException("请在播放视频时导入字幕。");
        });
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.UnicodeText)
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files) OpenPaths(files);
        else if (e.Data.GetData(DataFormats.UnicodeText) is string text && FileLibrary.IsStream(text.Trim())) OpenPaths([text]);
    }

    private (LibrarySource Source, string Path, IReadOnlyList<LibraryEntry> Items)? _directory;

    private async Task FolderAsync(Route route, CancellationToken ct, bool refresh)
    {
        if (route.Source is not { } source) { Navigate(Route.Sources); return; }
        // Paging, switching layouts and filtering share the completed directory listing.
        var entries = _directory is { } current && current.Source == source && current.Path == route.Path
            ? current.Items
            : await _app.Files.BrowseAsync(source, route.Path, ct, refresh);
        ct.ThrowIfCancellationRequested();
        _directory = (source, route.Path, entries);
        if (!string.IsNullOrWhiteSpace(route.Keyword))
            entries = entries.Where(e => e.Title.Contains(route.Keyword, StringComparison.CurrentCultureIgnoreCase) ||
                e.Group?.Contains(route.Keyword, StringComparison.CurrentCultureIgnoreCase) == true).ToArray();
        var videos = entries.Where(e => e.IsPlayable).ToList();
        var pictures = entries.Where(e => e.IsImage).ToList();
        var controls = Row();
        if (route.Path != "/")
            controls.Children.Add(Btn("上一级", () => Navigate(Route.Folder(source, FileLibrary.Parent(route.Path))), "InlineAction", Glyph.Up).Space(right: 8));
        if (videos.Count > 0)
            controls.Children.Add(Btn("播放全部", () => PlayEntries(source, videos, videos[0]), "Primary", Glyph.PlaySolid).Space(right: 8));
        bool list = route.AsList;
        controls.Children.Add(Symbol(list ? Glyph.Grid : Glyph.List, list ? "切换海报墙" : "切换列表",
            () => Navigate(route with { AsList = !list }, true), standalone: true));
        string? folderPath = route.Path == "/" ? null : FileLibrary.DisplayPath(source, route.Path);
        Page.Children.Add(PageHeading(route.Title, Format.Join(source.TypeName, $"{entries.Count:N0} 项", folderPath), controls));
        if (entries.Count == 0)
        {
            Empty("没有可显示的内容", string.IsNullOrWhiteSpace(route.Keyword) ? "此目录中未找到媒体文件或子目录。" : "试试其他搜索词。", glyph: Glyph.Folder);
            return;
        }
        int start = route.PageIndex * FilesPerPage;
        if (start >= entries.Count) { Navigate(route with { PageIndex = 0 }, true); return; }
        var subset = entries.Skip(start).Take(FilesPerPage).ToList();
        if (list) ShowRows(source, subset, videos, pictures, ct);
        else
        {
            var containers = subset.Where(e => e.IsFolder || e.IsPlaylist).ToList();
            if (containers.Count > 0)
            {
                var folders = new TilePanel(216, 12, 5, 12);
                foreach (var folder in containers)
                {
                    var text = new DockPanel();
                    text.Children.Add(Icon(folder.IsPlaylist ? Glyph.List : Glyph.Folder, 20, "Body").Space(right: 12));
                    text.Children.Add(Txt(folder.Name, 14, "Text", true));
                    var btn = LinkTo(Card(text, padding: 16), folder.Name, () => Navigate(Route.Folder(source, folder.Path, folder.Title)));
                    btn.ToolTip = folder.Name;
                    folders.Children.Add(btn);
                }
                Page.Children.Add(folders.Space(bottom: 24));
            }

            bool drive = source.Kind == SourceKind.PikPak;
            var grid = new TilePanel(drive ? Math.Max(224, Options.PosterWidth) : Options.PosterWidth) { IsPosterWall = true };
            foreach (var entry in subset.Where(i => i.IsPlayable))
            {
                var history = Options.History.FirstOrDefault(h => h.SourceId == source.Key && h.ItemId == entry.Path);
                string label = entry.IsDisc ? "DISC" : FileLabel(entry);
                var thumb = Artwork.File(_app, source, entry, 400);
                void Play() => PlayEntries(source, videos, entry);
                var tile = new Tile(entry.Title,
                    Format.Join(entry.Group, entry.Size != null ? Format.Size(entry.Size.Value) : label,
                        entry.Subtitles.Count > 0 ? $"{entry.Subtitles.Count} 字幕" : null),
                    thumb, () => { if (entry.Nfo != null) ShowMetadata(source, entry, Play); else Play(); },
                    entry.IsDisc ? Glyph.Disk : Glyph.Video, label,
                    Progress: history is { Duration: > 0 } ? 100 * history.Resume / history.Duration : 0,
                    Watched: history?.Completed == true, Play: Play);
                grid.Children.Add(Poster.Create(tile, _app.Art, ct, drive || source.Kind == SourceKind.Playlist));
            }
            if (grid.Children.Count > 0) Page.Children.Add(grid);

            if (subset.Any(e => e.IsImage))
            {
                if (grid.Children.Count > 0) Page.Children.Add(SectionHeading("图片"));
                var photos = new TilePanel(Math.Max(184, Options.PosterWidth)) { IsPosterWall = true };
                foreach (var entry in subset.Where(e => e.IsImage))
                {
                    string info = Format.Join(entry.Size is long size ? Format.Size(size) : null, entry.Modified?.ToString("yyyy-MM-dd"));
                    var tile = new Tile(entry.Name, info, _app.PikPakArt.For(source, entry),
                        () => OpenPictures(source, pictures, entry), Glyph.Photo);
                    photos.Children.Add(Poster.Create(tile, _app.Art, ct, true));
                }
                Page.Children.Add(photos);
            }
        }
        Pagination(route, entries.Count, FilesPerPage);
    }

    private static string FileLabel(LibraryEntry entry)
    {
        string ext = Path.GetExtension(entry.Name).TrimStart('.').ToUpperInvariant();
        return ext.Length is > 0 and <= 6 && ext.All(char.IsAsciiLetterOrDigit) ? ext : "";
    }

    private void ShowRows(LibrarySource source, List<LibraryEntry> entries, List<LibraryEntry> videos,
        List<LibraryEntry> pictures, CancellationToken ct)
    {
        var rows = new StackPanel();
        foreach (var entry in entries)
        {
            string icon = entry.IsFolder ? Glyph.Folder : entry.IsPlaylist ? Glyph.List : entry.IsImage ? Glyph.Photo :
                entry.IsDisc ? Glyph.Disk : Glyph.Play;
            var line = new DockPanel();
            var placeholder = Icon(icon, 18, entry.IsPlayable ? "Body" : "Text");
            if (source.Kind == SourceKind.PikPak && (entry.IsImage || entry.IsVideo))
            {
                var frame = new Grid { Width = 80, Height = 45, Background = ColorOf("Surface") }.Rounded(Corners.Control);
                frame.Children.Add(placeholder);
                var image = Poster.Cover();
                image.Tag = placeholder;
                RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
                frame.Children.Add(image);
                if (_app.PikPakArt.For(source, entry) is { } preview)
                    Poster.WhenNearViewport(image, preview, _app.Art, ct);
                line.Children.Add(frame.Space(right: 12));
            }
            else line.Children.Add(placeholder.Space(right: 12));
            var right = Row();
            if (entry.Subtitles.Count > 0) right.Children.Add(Icon(Glyph.Subtitle, 16, "Muted").Space(right: 12));
            var details = Txt(Format.Join(entry.Group, entry.Size != null ? Format.Size(entry.Size.Value) : null,
                entry.Modified?.ToString("yyyy-MM-dd")), 13, "Muted");
            details.MaxWidth = 288;
            if (details.Text.Length > 0) details.ToolTip = details.Text;
            right.Children.Add(details);
            if (entry.IsFolder || entry.IsPlaylist) right.Children.Add(Icon(Glyph.Right, 12, "Muted").Space(left: 12));
            line.Children.Add(Sides(Txt(entry.Name, 14).Space(right: 16), right));
            var button = Btn(entry.Name, () =>
            {
                if (entry.IsPlayable) PlayEntries(source, videos, entry);
                else if (entry.IsImage) OpenPictures(source, pictures, entry);
                else Navigate(Route.Folder(source, entry.Path, entry.Title));
            }, "Quiet");
            button.ToolTip = entry.Name;
            button.Padding = source.Kind == SourceKind.PikPak ? new(12, 8, 12, 8) : new(12);
            button.Content = line;
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            rows.Children.Add(button);
        }
        if (rows.Children.Count > 0) Page.Children.Add(Card(rows, padding: 4));
    }

    private PictureViewer? _pictures;
    private UIElement? _pictureFocus;

    private void OpenPictures(LibrarySource source, List<LibraryEntry> pictures, LibraryEntry entry)
    {
        if (_pictures != null || _closed) return;
        _searchTimer.Stop();
        _pictureFocus = Keyboard.FocusedElement as UIElement;
        LibraryContent.Visibility = Visibility.Hidden;
        NavigationGlass.IsEnabled = false;
        _pictures = new PictureViewer(_app, source, pictures, pictures.IndexOf(entry), PageToken, ClosePictures);
        Panel.SetZIndex(_pictures, 5);
        Shell.Children.Add(_pictures);
        _pictures.Focus();
    }

    private void ClosePictures()
    {
        if (_pictures == null) return;
        _pictures.Stop();
        Shell.Children.Remove(_pictures);
        _pictures = null;
        if (_closed) return;
        NavigationGlass.IsEnabled = true;
        LibraryContent.Visibility = Visibility.Visible;
        if (_pictureFocus?.IsVisible == true) _pictureFocus.Focus();
        _pictureFocus = null;
    }

    private void ShowMetadata(LibrarySource source, LibraryEntry entry, Action play) => StartWhenReady(async ct =>
    {
        MediaItem? metadata;
        try { metadata = await _app.Files.ReadMetadataAsync(source, entry, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is System.Xml.XmlException or InvalidDataException or
                  IOException or HttpRequestException or UnauthorizedAccessException or ServiceException or OperationCanceledException)
        {
            if (Sheet.Confirm(this, "影片信息不可用", "无法读取这部影片的 NFO 文件。仍可直接打开视频。", "播放", destructive: false) &&
                !ct.IsCancellationRequested) play();
            return;
        }
        ct.ThrowIfCancellationRequested();
        if (metadata == null) { play(); return; }
        var dialog = new Sheet(this, metadata.Name, 552);
        dialog.Hint(Format.Join(metadata.Facts, metadata.Rating == "" ? null : $"评分 {metadata.Rating}"));
        if (metadata.Overview != null)
            dialog.Body.Children.Add(Txt(metadata.Overview, 14, "Body", wrap: true).Space(top: 16));
        if (metadata.People?.Length > 0)
            dialog.Hint("演职员  " + string.Join("、", metadata.People.Take(10).Select(p => p.Name)));
        dialog.Submit("播放", _ => Task.CompletedTask);
        if (dialog.ShowDialog() == true && !ct.IsCancellationRequested) play();
    });

    private void PlayEntries(LibrarySource source, List<LibraryEntry> videos, LibraryEntry selected)
    {
        int index = videos.IndexOf(selected);
        if (index < 0) { Toast("这项内容已变化，请刷新目录后重试。"); return; }
        PlayQueue(videos.Select(v => PlayItem.FromEntry(source, v)).ToList(), index);
    }

    private Tile ToHistoryTile(HistoryEntry h)
    {
        var source = Options.Sources.FirstOrDefault(s => s.Key == h.SourceId);
        Artwork? art = source?.Kind == SourceKind.Emby && h.PosterItem != null ?
            Artwork.Server(_app.ClientFor(source), new(h.PosterItem, h.PosterType, h.PosterTag, 520)) :
            source?.Kind == SourceKind.PikPak ? PikPakArtwork.FromHistory(source, h) :
            Artwork.Local(_app.Files, source, h.ItemId, 520);
        void Play() => Resume(h);
        // Older records have no media type. Open their details without guessing
        // from a title or fetching metadata for the entire history.
        Action open = Play;
        Action? quickPlay = Play;
        if (source is { Kind: SourceKind.Emby } && h.EmbyType is null or "" or "Movie" or "Episode")
        {
            open = () => OpenHistoryDetails(source, h);
            if (h.EmbyType != "Episode") quickPlay = null;
        }
        return new(h.Title, Format.Join(h.Date.LocalDateTime.ToString("MM-dd HH:mm"), h.Progress), art, open,
            Glyph.Video, source?.TypeName ?? "本地", Progress: h.Duration > 0 ? h.Resume * 100 / h.Duration : 0,
            Watched: h.Completed, Play: quickPlay);
    }

    private void OpenHistoryDetails(LibrarySource source, HistoryEntry record)
    {
        // Emby item IDs are scoped to the source. Never resolve an ID from a
        // different history against the active server, even if it happens to exist.
        if (source.Key != Emby?.Server.Key)
        {
            var dialog = new Sheet(this, "切换服务器");
            dialog.Hint($"这条记录来自 {Format.Join(source.Name, source.UserName)}。切换到该账号后查看详情。");
            IReadOnlyList<MediaItem>? views = null;
            dialog.Submit("切换并查看", async ct => views = await _app.ClientFor(source).ViewsAsync(ct));
            if (dialog.ShowDialog() != true || views == null || !Options.Sources.Contains(source)) return;
            ActivateServer(source, views);
            _history.Push(Route.History, 0);
        }
        Navigate(new(Section.Detail, record.Title, record.ItemId));
    }

    private void ShowHistory()
    {
        Page.Children.Add(PageHeading("播放历史", $"本机最近 {Options.History.Count} 条记录",
            Options.History.Count == 0 ? null : Btn("清空历史", () =>
            {
                if (!Sheet.Confirm(this, "清空播放历史", "此操作只清除本机播放记录，服务器中的观看进度会保留。", "清空")) return;
                Options.History.Clear();
                InvalidatePages();
                _app.Save();
                Refresh();
            }, "InlineAction", Glyph.Remove)));
        if (Options.History.Count == 0)
        {
            Empty("还没有播放记录", Options.KeepHistory ? "播放影片后，可以从这里继续观看。" : "已关闭本机历史记录，可在设置中开启。",
                "打开文件", PickFiles, Glyph.Clock);
            return;
        }
        foreach (var group in Options.History.GroupBy(h => h.Date.LocalDateTime.Date))
        {
            var day = group.Key;
            var name = day == DateTime.Today ? "今天" : day == DateTime.Today.AddDays(-1) ? "昨天" : day.ToString("yyyy 年 M 月 d 日");
            Page.Children.Add(Txt(name, 16, "Text", true).Space(top: 8, bottom: 12));
            var grid = new TilePanel(220, 16, 6, 16);
            foreach (var record in group)
            {
                var tile = Poster.Create(ToHistoryTile(record), _app.Art, PageToken, true);
                var cell = new Grid();
                cell.Children.Add(tile);
                var remove = Symbol(Glyph.Close, "删除这条记录", () => { Options.History.Remove(record); InvalidatePages(); _app.Save(); Refresh(); }, 12);
                remove.Height = remove.Width = 28;
                remove.VerticalAlignment = VerticalAlignment.Top;
                remove.HorizontalAlignment = HorizontalAlignment.Right;
                var chip = Card(remove, GlassKind.Badge, Corners.Control);
                chip.VerticalAlignment = VerticalAlignment.Top;
                chip.HorizontalAlignment = HorizontalAlignment.Right;
                cell.Children.Add(chip.Space(top: 8, right: 8));
                grid.Children.Add(cell);
            }
            Page.Children.Add(grid.Space(bottom: 16));
        }
    }
}
