using System.Windows.Automation;
using Microsoft.Win32;

namespace LovisPlayer.Desktop;

public partial class MainWindow
{
    private static string SourceIcon(SourceKind kind) => kind switch
    {
        SourceKind.Emby => Glyph.Internet,
        SourceKind.WebDav => Glyph.Library,
        SourceKind.OpenList or SourceKind.PikPak => Glyph.Cloud,
        SourceKind.Playlist => Glyph.List,
        _ => Glyph.Folder
    };

    private const string PlaybackThreadsHelp = "仅支持分段读取的 HTTP(S) 原文件可使用多线程。HLS 和转码视频使用单线程。";

    private static ComboBox PlaybackThreadPicker(LibrarySource? source, Action<int> change)
    {
        var picker = Choices(Enumerable.Range(1, LibrarySource.MaxPlaybackThreads).Select(n => $"{n} 线程"),
            (source?.PlaybackThreads ?? 1) - 1, index => change(index + 1));
        AutomationProperties.SetName(picker, "播放线程数");
        AutomationProperties.SetHelpText(picker, PlaybackThreadsHelp);
        return picker;
    }

    private static void AddPlaybackThreads(Sheet dialog, LibrarySource? source, Action<int> change) =>
        dialog.Body.Children.Add(Labeled("播放线程数", PlaybackThreadPicker(source, change), PlaybackThreadsHelp));

    private void ShowSources()
    {
        Page.Children.Add(PageHeading("媒体源", "管理服务器、网络位置和本地目录", Btn("添加媒体源", ChooseSource, "Primary", Glyph.Add)));
        if (Options.Sources.Count != 0)
        {
            foreach (var source in Options.Sources)
            {
                bool active = source.Key == Emby?.Server.Key;
                var icon = Card(Icon(SourceIcon(source.Kind), 20, active ? "BrandAccent" : "Body"),
                    GlassKind.Inset, Corners.Control);
                icon.Width = icon.Height = 44;
                var row = new DockPanel();
                row.Children.Add(icon.Space(right: 16));
                string detail = source.Kind == SourceKind.PikPak
                    ? Format.Join(source.TypeName, source.Secret.Length == 0 ? "需要重新授权" : "只读访问")
                    : Format.Join(source.TypeName, source.Kind == SourceKind.Emby ? source.UserName : null, source.SafeAddress);
                var label = Column(Txt(source.Name, 16, "Text", true), Txt(detail, 13, "Muted").Space(top: 4));
                label.VerticalAlignment = VerticalAlignment.Center;
                row.Children.Add(label);
                var actions = Row();
                if (active) actions.Children.Add(Pill("当前服务器", GlassKind.Inset).Space(right: 12));
                if (source.Kind != SourceKind.Folder)
                {
                    var threads = PlaybackThreadPicker(source, value =>
                    {
                        source.PlaybackThreads = value;
                        _app.Save();
                    });
                    threads.ToolTip = "播放线程数 · 下次播放时生效\n" + PlaybackThreadsHelp;
                    actions.Children.Add(threads.Space(right: 12));
                }
                actions.Children.Add(Btn(source.Kind == SourceKind.Emby && !active ? "切换" : "打开", () => OpenSource(source)));
                var edit = source.Kind == SourceKind.PikPak ? Btn("重新授权", () => Edit(source), "SoftAction") :
                    Symbol(Glyph.Edit, source.Kind == SourceKind.Emby ? "重新登录" : "编辑", () => Edit(source));
                actions.Children.Add(edit.Space(left: 8));
                actions.Children.Add(Symbol(Glyph.Remove, "移除", () => Remove(source)).Space(left: 4));
                Page.Children.Add(Card(Sides(row.Space(right: 16), actions), padding: 16).Space(bottom: 12));
            }
        }
        else
        {
            var grid = new TilePanel(240, 16, 3, 16);
            grid.Children.Add(QuickAction("连接飞牛影视", "局域网媒体库与续播", Glyph.Internet, () => AddEmby(fnTv: true)));
            grid.Children.Add(QuickAction("连接 Emby", "电影与剧集", Glyph.Internet, () => AddEmby()));
            grid.Children.Add(QuickAction("文件夹 / SMB", "本地目录和网络共享", Glyph.Folder, () => AddFolder()));
            grid.Children.Add(QuickAction("WebDAV", "访问 NAS 和文件服务器", Glyph.Library, () => AddLocation(SourceKind.WebDav)));
            grid.Children.Add(QuickAction("OpenList / AList", "连接已挂载的网盘", Glyph.Cloud, () => AddLocation(SourceKind.OpenList)));
            grid.Children.Add(QuickAction("播放列表", "导入 M3U 或 M3U8", Glyph.List, () => AddLocation(SourceKind.Playlist)));
            grid.Children.Add(QuickAction("播放链接", "HTTP、RTSP 等", Glyph.Link, OpenUrl));
            Page.Children.Add(grid);
        }
        Page.Children.Add(SectionHeading("网盘"));
        var pikpak = Column(Txt("PikPak", 16, "Text", true),
            Txt("在浏览器中授权后，可只读浏览个人网盘、查看图片和播放视频。", 14, "Body", wrap: true).Space(top: 6));
        Page.Children.Add(Card(Sides(pikpak.Space(right: 16), Btn("连接 PikPak", () => AddPikPak(), "Primary", Glyph.Cloud)),
            padding: 24).Space(bottom: 12));
        var explain = Column(Txt("使用网关或本地挂载", 16, "Text", true),
            Txt("已通过 OpenList、AList 或 WebDAV 挂载的网盘可以直接浏览。同步到 Windows 的网盘目录可作为本地文件夹添加。", 14, "Body", wrap: true).Space(top: 8),
            Txt("115、123 云盘、阿里云盘、百度网盘、夸克和 OneDrive 的独立账号授权暂未接入。", 13, "Muted", wrap: true).Space(top: 8),
            Row(Btn("连接网关", () => AddLocation(SourceKind.OpenList), "ButtonBase", Glyph.Cloud),
                Btn("添加挂载目录", () => AddFolder(), "SoftAction", Glyph.Folder).Space(left: 8)).Space(top: 16));
        Page.Children.Add(Card(explain, padding: 24));
    }

    private void ChooseSource() => ChooseSource(false);

    private void ChooseSource(bool network)
    {
        var dialog = new Sheet(this, network ? "网盘与 NAS" : "添加媒体源");
        dialog.Option("飞牛影视（局域网）", "通过 IP 连接，读取并同步播放进度", Glyph.Internet, () => AddEmby(fnTv: true));
        if (!network) dialog.Option("Emby", "从服务器同步媒体库、收藏与进度", Glyph.Internet, () => AddEmby());
        dialog.Option("PikPak", "在浏览器中授权，查看网盘图片和播放视频", Glyph.Cloud, () => AddPikPak());
        dialog.Option("本地目录 / SMB", "文件夹、映射驱动器和 Windows 共享", Glyph.Folder, () => AddFolder());
        dialog.Option("WebDAV", "通过 HTTP 或 HTTPS 浏览远程文件", Glyph.Library, () => AddLocation(SourceKind.WebDav));
        dialog.Option("OpenList / AList", "访问网关中已挂载的网盘", Glyph.Cloud, () => AddLocation(SourceKind.OpenList));
        if (!network) dialog.Option("播放列表", "导入本地 M3U、M3U8 或网络订阅", Glyph.List, () => AddLocation(SourceKind.Playlist));
        if (network) dialog.Hint("其他网盘可通过 WebDAV、OpenList 或本地挂载访问。");
        dialog.ShowDialog();
    }

    private void Edit(LibrarySource source)
    {
        switch (source.Kind)
        {
            case SourceKind.Emby: AddEmby(source); break;
            case SourceKind.PikPak: AddPikPak(source); break;
            case SourceKind.Folder: AddFolder(source); break;
            default: AddLocation(source.Kind, source); break;
        }
    }

    private void AddEmby(LibrarySource? previous = null, bool fnTv = false)
    {
        fnTv = previous?.IsFnTv ?? fnTv;
        var dialog = new Sheet(this, previous != null ? "重新登录" : fnTv ? "连接飞牛影视" : "连接 Emby");
        var address = Field(previous?.Address ?? "", "服务器地址");
        var name = Field(previous?.UserName ?? "", "用户名");
        if (previous != null) { address.IsReadOnly = true; name.IsReadOnly = true; }
        var secret = new PasswordBox { MaxLength = 1024 };
        dialog.Body.Children.Add(Labeled("服务器地址", address, fnTv ? "例如 http://192.168.1.20:8005，仅限可信局域网" : "例如 https://emby.example.com 或 http://192.168.1.20:8096"));
        dialog.Body.Children.Add(Labeled("用户名", name));
        dialog.Body.Children.Add(Labeled("密码", secret));
        var insecure = Txt("HTTP 会以明文发送密码和令牌，请仅在可信的局域网中使用。", 12, "Star", wrap: true).Space(top: 12);
        void Warn() => insecure.Visibility = fnTv && !address.Text.Contains("://") ||
            address.Text.Trim().StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible : Visibility.Collapsed;
        Warn();
        address.TextChanged += (_, _) => Warn();
        dialog.Body.Children.Add(insecure);
        // Adding an account can resolve to an existing source. Keep its preference unless explicitly changed.
        int? playbackThreads = null;
        AddPlaybackThreads(dialog, previous, value => playbackThreads = value);
        dialog.Hint("只保存当前 Windows 用户加密的登录令牌。");
        LibrarySource? connected = null;
        dialog.Submit("登录", async ct =>
        {
            var known = previous ?? (fnTv ? null : Options.Sources.FirstOrDefault(s => s.Kind == SourceKind.Emby &&
                s.UserName.Equals(name.Text.Trim(), StringComparison.OrdinalIgnoreCase) &&
                s.Address == Endpoints.Normalize(address.Text, emby: true).AbsoluteUri));
            var device = known?.DeviceId ?? (known == null ? Guid.NewGuid().ToString("N") : Options.DeviceId);
            var result = fnTv
                ? await FnTvClient.LoginAsync(_app.Http, address.Text, name.Text, secret.Password, device, ct)
                : await EmbyClient.LoginAsync(_app.Http, address.Text, name.Text, secret.Password, device, ct);
            ct.ThrowIfCancellationRequested();
            var match = previous ?? Options.Sources.FirstOrDefault(s => s.Kind == SourceKind.Emby &&
                s.IsFnTv == fnTv && s.ServerId == result.ServerId && s.UserId == result.UserId && s.Address == result.Address);
            if (match != null && result.ServerId == match.ServerId && result.UserId == match.UserId)
            {
                match.DeviceId = device;
                match.Secret = result.Secret;
                match.Name = result.Name;
                connected = match;
            }
            else connected = result;
            if (playbackThreads is int count) connected.PlaybackThreads = count;
        });
        dialog.Loaded += (_, _) => { if (previous == null) address.Focus(); else secret.Focus(); };
        bool ok = dialog.ShowDialog() == true;
        secret.Clear();
        if (ok && connected != null)
        {
            if (!Options.Sources.Contains(connected)) Options.Sources.Add(connected);
            SelectServer(connected);
        }
    }

    private void SwitchAccount()
    {
        var dialog = new Sheet(this, "切换服务器");
        foreach (var source in Options.Sources.Where(s => s.Kind == SourceKind.Emby))
            dialog.Option(source.Name, Format.Join(source.UserName, source.SafeAddress), Glyph.Internet,
                () => SelectServer(source), source.Key == Emby?.Server.Key);
        dialog.Option("本地用户", "仅查看本机播放记录与文件来源", Glyph.Folder, () => SelectServer(null), Emby == null);
        dialog.Option("连接飞牛影视", "添加局域网账号", Glyph.Add, () => AddEmby(fnTv: true));
        dialog.Option("连接其他服务器", "添加 Emby 账号", Glyph.Add, () => AddEmby());
        dialog.ShowDialog();
    }

    private void SelectServer(LibrarySource? server)
    {
        ActivateServer(server);
        Navigate(Route.Home);
    }

    private void ActivateServer(LibrarySource? server, IReadOnlyList<MediaItem>? views = null)
    {
        _app.Select(server);
        _views = views ?? [];
        _history.Clear();
    }

    private void OpenSource(LibrarySource source)
    {
        if (source.Kind == SourceKind.Emby) SelectServer(source);
        else Navigate(Route.Folder(source));
    }

    private void Remove(LibrarySource source)
    {
        if (!Sheet.Confirm(this, "移除媒体源", $"移除“{source.Name}”和该来源的本机播放记录？原始文件和服务器媒体库会保留。", "移除")) return;
        bool active = source.Key == Emby?.Server.Key;
        if (source.Kind == SourceKind.Emby)
        {
            var client = _app.ClientFor(source);
            _ = RevokeAsync(client);
        }
        if (source.Kind == SourceKind.PikPak)
        {
            InvalidatePages();
            _ = RevokePikPakAsync(source);
        }
        Options.Forget(source);
        if (active) { _app.Select(Options.ActiveSource); _views = []; }
        _app.Save();
        _history.Clear();
        Navigate(Route.Sources);
    }

    private async Task RevokeAsync(EmbyClient client)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            await client.LogoutAsync(timeout.Token);
        }
        catch (Exception) { Toast("本地登录信息已清除，服务器未确认注销。"); }
    }

    private void AddFolder(LibrarySource? previous = null, string? preset = null)
    {
        if (previous == null && preset == null)
        {
            var picker = new OpenFolderDialog { Title = "选择文件夹或网络共享" };
            if (picker.ShowDialog(this) != true) return;
            preset = picker.FolderName;
        }
        AddLocation(SourceKind.Folder, previous, preset);
    }

    private void AddLocation(SourceKind kind, LibrarySource? previous = null, string? preset = null)
    {
        string section = kind switch
        {
            SourceKind.WebDav => "WebDAV",
            SourceKind.OpenList => "OpenList / AList",
            SourceKind.Playlist => "播放列表",
            _ => "目录"
        };
        var dialog = new Sheet(this, $"{(previous == null ? "添加" : "编辑")}{section}", 480);
        var address = Field(previous?.Address ?? preset ?? "", "地址");
        var name = Field(previous?.Name ?? "", "名称");
        var user = Field(previous?.UserName ?? "", "用户名");
        var root = Field(previous?.Root ?? "/", "起始目录");
        var password = new PasswordBox { MaxLength = 8192 };
        CheckBox? reuse = null;
        var note = kind switch
        {
            SourceKind.WebDav => "例如 https://nas.example.com/dav/，请使用 HTTPS。",
            SourceKind.OpenList => "输入网关根地址，例如 https://cloud.example.com。",
            SourceKind.Playlist => "本地 M3U / M3U8 文件路径或 HTTP(S) 订阅地址。",
            _ => @"支持本机目录、映射盘或 \\NAS\Movies。共享凭据由 Windows 管理。"
        };
        FrameworkElement location = address;
        if (kind is SourceKind.Folder or SourceKind.Playlist)
        {
            var browse = Symbol(Glyph.Folder, "浏览", () =>
            {
                if (kind == SourceKind.Folder)
                {
                    var picker = new OpenFolderDialog { Title = "选择文件夹或网络共享" };
                    if (picker.ShowDialog(dialog) == true) address.Text = picker.FolderName;
                }
                else
                {
                    var picker = new OpenFileDialog { Filter = "播放列表|*.m3u;*.m3u8" };
                    if (picker.ShowDialog(dialog) == true) address.Text = picker.FileName;
                }
            }, standalone: true);
            location = Sides(address, browse.Space(left: 8));
        }
        dialog.Body.Children.Add(Labeled("地址", location, note));
        dialog.Body.Children.Add(Labeled("显示名称（可选）", name));
        if (kind == SourceKind.WebDav) dialog.Body.Children.Add(Labeled("用户名（可选）", user));
        if (kind == SourceKind.OpenList) dialog.Body.Children.Add(Labeled("起始目录", root));
        if (kind is SourceKind.WebDav or SourceKind.OpenList)
        {
            if (previous?.Secret.Length > 0)
            {
                reuse = Switch(true, value =>
                {
                    password.IsEnabled = !value;
                    if (value) password.Clear();
                }, "使用已保存的凭据");
                password.IsEnabled = false;
                dialog.Body.Children.Add(reuse.Space(top: 16));
            }
            var warning = Txt("", 13, "Star", wrap: true).Space(top: 12);
            void Changed()
            {
                password.Clear();
                bool eligible = SourceEdit.CanReuseSecret(previous, address.Text, user.Text);
                if (reuse != null)
                {
                    reuse.IsEnabled = eligible;
                    if (!eligible) reuse.IsChecked = false;
                    password.IsEnabled = reuse.IsChecked != true;
                }
                warning.Text = address.Text.TrimStart().StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    ? "HTTP 连接会明文传输凭据，请仅在可信局域网中使用。"
                    : reuse != null && !eligible ? "站点或账号已变更。如需认证，请重新填写凭据。" : "";
                warning.Visibility = warning.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            address.TextChanged += (_, _) => Changed();
            user.TextChanged += (_, _) => Changed();
            Changed();
            dialog.Body.Children.Add(Labeled(kind == SourceKind.WebDav ? "密码" : "访问令牌（匿名访问可留空）", password));
            dialog.Body.Children.Add(warning);
            dialog.Hint("凭据会使用当前 Windows 账号加密保存。");
        }
        int playbackThreads = previous?.PlaybackThreads ?? 1;
        if (kind != SourceKind.Folder) AddPlaybackThreads(dialog, previous, value => playbackThreads = value);
        LibrarySource? source = null;
        IReadOnlyList<LibraryEntry>? verifiedEntries = null;
        dialog.Submit("验证并保存", async ct =>
        {
            string path = address.Text.Trim().Trim('"');
            if (path.Length == 0) throw new ArgumentException("请输入地址。");
            if (kind is SourceKind.WebDav or SourceKind.OpenList) path = Endpoints.Normalize(path).AbsoluteUri;
            if (kind == SourceKind.Folder && !Path.IsPathFullyQualified(path)) throw new ArgumentException("请填写完整的目录路径。");
            string label = name.Text.Trim();
            if (label.Length == 0) label = Uri.TryCreate(path, UriKind.Absolute, out var uri) && !uri.IsFile
                ? uri.Host : Path.GetFileName(path.TrimEnd('\\', '/'));
            bool keepId = previous != null && SourceEdit.SameLibrary(previous, path, root.Text, user.Text);
            bool keepSecret = reuse?.IsChecked == true && SourceEdit.CanReuseSecret(previous, path, user.Text);
            var candidate = new LibrarySource
            {
                Address = path,
                Root = root.Text.Trim(),
                Key = keepId ? previous!.Key : Guid.NewGuid().ToString("N"),
                Kind = kind,
                Name = label.Length == 0 ? path : label,
                UserName = user.Text.Trim(),
                PlaybackThreads = playbackThreads,
                Secret = keepSecret ? previous!.Secret : password.Password
            };
            verifiedEntries = await _app.Files.BrowseAsync(candidate, ct: ct);
            ct.ThrowIfCancellationRequested();
            if (!keepId && previous != null && (Options.History.Any(h => h.SourceId == previous.Key) ||
                Options.SkipRules.Keys.Any(k => k.StartsWith(previous.Key + "/", StringComparison.Ordinal))) &&
                !Sheet.Confirm(dialog, "更换媒体源", "新位置已验证。替换后将清除旧位置的本机历史和跳过规则，不会改动原始文件。", "替换"))
                throw new ArgumentException("保留了原媒体源。可取消编辑，另行添加新的位置。");
            source = candidate;
        });
        bool ok = dialog.ShowDialog() == true;
        password.Clear();
        if (!ok || source == null) return;
        if (previous != null)
        {
            if (source.Key != previous.Key) Options.Forget(previous);
            else Options.Sources.Remove(previous);
            _history.Clear();
        }
        Options.Sources.Add(source);
        _app.Save();
        if (verifiedEntries != null) _directory = (source, "/", verifiedEntries);
        Navigate(Route.Folder(source));
    }
}
