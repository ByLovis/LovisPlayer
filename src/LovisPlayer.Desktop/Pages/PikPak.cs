using System.Diagnostics;

namespace LovisPlayer.Desktop;

public partial class MainWindow
{
    internal Action<Uri> LaunchPikPakBrowser { get; init; } = OpenPikPakBrowser;

    private void AddPikPak(LibrarySource? previous = null)
    {
        var dialog = new Sheet(this, previous == null ? "连接 PikPak" : "重新授权 PikPak", 480);
        bool separate = previous is { UserId.Length: 0 };
        var name = Field(separate ? "" : previous?.Name ?? "", "显示名称");
        name.MaxLength = 64;
        dialog.Hint("在系统浏览器中登录 PikPak，允许「查看与下载您的文件」。播放器只读取目录和媒体，不会修改或删除网盘文件。");
        dialog.Hint("浏览时会缓存缩略图。屏幕内缺少预览的视频会自动取帧，每个最多读取 2 MiB 视频数据。");
        dialog.Body.Children.Add(Labeled("显示名称（可选）", name, "用于在侧栏区分账号，默认显示 PikPak。"));
        int? playbackThreads = null;
        AddPlaybackThreads(dialog, separate ? null : previous, value => playbackThreads = value);
        if (separate) dialog.Hint("原连接没有可核对的账号标识。本次会新建独立的媒体源，保留原连接和播放记录。");
        else if (previous != null) dialog.Hint("请授权原账号。要使用其他账号，请另行添加媒体源。");
        dialog.Hint("登录凭据由当前 Windows 用户加密保存。可在「媒体源」中移除连接。");
        var status = Txt("", 14, "BrandAccent", wrap: true).Space(top: 12);
        status.Visibility = Visibility.Collapsed;
        dialog.Body.Children.Add(status);

        LibrarySource? connected = null;
        IReadOnlyList<LibraryEntry>? entries = null;
        dialog.Submit("在浏览器中授权", async ct =>
        {
            status.Text = "等待浏览器授权，请在 5 分钟内完成登录…";
            status.Visibility = Visibility.Visible;
            try
            {
                var existing = Options.Sources.Where(s => s.Kind == SourceKind.PikPak).ToArray();
                var candidate = await _app.Files.ConnectPikPakAsync(LaunchPikPakBrowser, name.Text, separate ? [] : existing, ct);
                ct.ThrowIfCancellationRequested();
                if (previous != null && !separate)
                {
                    if (candidate.UserId.Length == 0)
                        throw new ServiceException("暂时无法核对原账号。已保留原连接，可用「连接 PikPak」单独添加。");
                    if (previous.UserId != candidate.UserId)
                        throw new ServiceException("本次授权的账号与原账号不同。已保留原连接，请切换账号或另行添加。");
                }
                if (name.Text.Trim().Length == 0 && existing.All(s => s.Key != candidate.Key))
                {
                    for (int i = 2; existing.Any(s => s.Name == candidate.Name); i++) candidate.Name = $"PikPak {i}";
                }
                status.Text = "正在读取网盘目录…";
                entries = await _app.Files.BrowseAsync(candidate, ct: ct);
                ct.ThrowIfCancellationRequested();
                if (playbackThreads is int count) candidate.PlaybackThreads = count;
                connected = candidate;
            }
            finally { status.Visibility = Visibility.Collapsed; }
        });

        if (dialog.ShowDialog() != true || connected == null || entries == null) return;
        int index = Options.Sources.FindIndex(s => s.Key == connected.Key);
        if (index >= 0)
        {
            _ = _app.Files.DisconnectPikPakAsync(Options.Sources[index], revoke: false);
            Options.Sources[index] = connected;
            InvalidatePages();
            _history.Clear();
        }
        else Options.Sources.Add(connected);
        _app.Save();
        _directory = (connected, "/", entries);
        Navigate(Route.Folder(connected));
    }

    private static void OpenPikPakBrowser(Uri authorization)
    {
        try { Process.Start(new ProcessStartInfo(authorization.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new ServiceException("无法打开 PikPak 授权页，请检查系统默认浏览器。");
        }
    }

    private async Task RevokePikPakAsync(LibrarySource source)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await _app.Files.DisconnectPikPakAsync(source, revoke: true, timeout.Token);
        }
        catch (Exception)
        {
            if (!_closed) Toast("已移除本机连接。请在 PikPak「已连接的应用」中确认授权已撤销。");
        }
    }
}
