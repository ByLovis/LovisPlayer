using System.Diagnostics;
using System.Windows.Automation;

namespace LovisPlayer.Desktop;

public partial class MainWindow
{
    private static readonly Version InstalledVersion = Version.Parse(Endpoints.ClientVersion);
    private static string VersionLabel => GitHubReleases.IsLocalBuild ? $"{InstalledVersion} 本地开发版" : InstalledVersion.ToString();
    private CancellationTokenSource? _updateRequest;
    private CancellationTokenSource? _transfer;
    private string? _downloaded, _updateError;
    private int _downloadPercent;
    private bool _installing;
    private readonly bool _installed = UpdateInstaller.Installed;
    private bool _automaticUpdate;
    private ReleaseCheck? _updateResult;
    private event Action? UpdateStatusChanged;

    private void SetAutoCheckUpdates(bool enabled)
    {
        Options.AutoCheckUpdates = enabled;
        if (!enabled && _automaticUpdate) _updateRequest?.Cancel();
    }

    private async Task CheckAfterStartupAsync()
    {
        // Yield the first render and direct-file launches to the media library and player.
        await Task.Delay(TimeSpan.FromSeconds(2));
        if (_closed || !IsVisible || _player != null || !Options.AutoCheckUpdates) return;
        var elapsed = DateTimeOffset.UtcNow - Options.LastUpdateCheckUtc;
        if (elapsed >= TimeSpan.Zero && elapsed < TimeSpan.FromHours(24)) return;
        await CheckForUpdatesAsync(automatic: true);
    }

    private async Task CheckForUpdatesAsync(bool automatic)
    {
        if (_closed || _updateRequest != null || _transfer != null || _downloaded != null) return;
        _updateError = null;
        using var request = new CancellationTokenSource();
        _updateRequest = request;
        _automaticUpdate = automatic;
        UpdateStatusChanged?.Invoke();
        try
        {
            var result = await GitHubReleases.CheckAsync(_app.UpdatesHttp, InstalledVersion, request.Token);
            if (_closed || request.IsCancellationRequested) return;
            RememberRelease(result);
            if (automatic && result.Status == ReleaseStatus.Available && _player == null && IsVisible)
                Toast($"发现 LovisPlayer {result.Latest}，请在「设置 → 关于」查看");
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            _automaticUpdate = false;
            _updateRequest = null;
            if (!_closed) UpdateStatusChanged?.Invoke();
        }
    }

    private void RememberRelease(ReleaseCheck result)
    {
        _updateResult = result;
        Options.LastUpdateCheckUtc = DateTimeOffset.UtcNow;
        if (result.Status is ReleaseStatus.Available or ReleaseStatus.Current or ReleaseStatus.NotPublished)
            Options.LatestReleaseVersion = result.Latest?.ToString();
        _app.Save();
    }

    private void DiscardDownloadedUpdate()
    {
        if (_downloaded != null) UpdateInstaller.Delete(_downloaded);
        _downloaded = null;
    }

    private async Task TransferUpdateAsync()
    {
        if (_closed || _updateRequest != null || _transfer != null) return;
        using var request = new CancellationTokenSource();
        _transfer = request;
        _installing = _downloaded != null;
        _downloadPercent = 0;
        _updateError = null;
        UpdateStatusChanged?.Invoke();
        try
        {
            // Only a version number is stored in the profile. Never trust a persisted URL or hash.
            if (_updateResult?.Package == null)
            {
                var result = await GitHubReleases.CheckAsync(_app.UpdatesHttp, InstalledVersion, request.Token);
                if (_closed || request.IsCancellationRequested) return;
                RememberRelease(result);
            }
            if (_updateResult?.Package is not { } package) return;
            if (_downloaded == null)
            {
                var progress = new Progress<int>(percent =>
                {
                    if (_transfer != request || request.IsCancellationRequested) return;
                    _downloadPercent = percent;
                    UpdateStatusChanged?.Invoke();
                });
                _downloaded = await package.DownloadAsync(_app.UpdatesHttp, UpdateInstaller.Folder(_app), progress, request.Token);
                if (_closed || request.IsCancellationRequested) DiscardDownloadedUpdate();
                else if (UpdateStatusChanged == null && _player == null && IsVisible)
                    Toast("新版已下载并校验，可在「设置 → 关于」安装");
                return;
            }

            using var file = await package.OpenVerifiedAsync(_downloaded, request.Token);
            if (_closed || request.IsCancellationRequested) return;
            if (_player != null || _retiring.Count > 0 || !IsVisible)
            {
                _updateError = "请结束播放后再安装更新";
                return;
            }
            _app.Store.Save();
            UpdateInstaller.Launch(_downloaded, package.Version, _installed);
            _downloaded = null; // Setup now owns the file.
            Close();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (SettingsWriteException e)
        {
            _updateError = e.Message;
        }
        catch (InvalidDataException)
        {
            _updateError = "更新包校验失败，请重新检查更新";
            DiscardDownloadedUpdate();
            _updateResult = null;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            _updateError = "下载中断，请检查网络后重试";
        }
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            _updateError = "已取消安装";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception or System.Security.Cryptography.CryptographicException
            or System.Text.Json.JsonException or ArgumentException or NotSupportedException)
        {
            if (e is FileNotFoundException or DirectoryNotFoundException) DiscardDownloadedUpdate();
            _updateError = _installing ? "无法启动更新，请检查文件和权限后重试" : "无法保存更新包，请检查磁盘空间和权限";
        }
        finally
        {
            _transfer = null;
            _installing = false;
            if (!_closed) UpdateStatusChanged?.Invoke();
        }
    }

    private FrameworkElement UpdateSettings()
    {
        var label = Txt("", 14, "Text", true, wrap: true);
        AutomationProperties.SetLiveSetting(label, AutomationLiveSetting.Polite);
        var detail = Txt("", 12.5, "Muted", wrap: true);
        var check = Btn("检查更新", () => _ = CheckForUpdatesAsync(automatic: false), "SoftAction");
        var release = Btn("查看发布页", () => OpenGitHub(latestRelease: true), "SoftAction");
        var download = Btn("下载更新", () => _ = TransferUpdateAsync(), "Primary");
        var cancel = Btn("取消下载", () => _transfer?.Cancel(), "SoftAction");
        var discard = Btn("删除更新包", () =>
        {
            if (_transfer != null || _downloaded == null) return;
            DiscardDownloadedUpdate();
            _updateError = null;
            _updateResult = null;
            UpdateStatusChanged?.Invoke();
        }, "SoftAction");
        var track = new Grid { Height = 3, Background = ColorOf("Muted"), Opacity = .8 }.Rounded(1.5);
        var fill = new Border { Background = ColorOf("Text"), RenderTransformOrigin = new Point(0, .5) };
        track.Children.Add(fill);
        var info = Column(label, detail.Space(top: 4), track.Space(top: 8));
        info.VerticalAlignment = VerticalAlignment.Center;
        var row = Sides(info.Space(right: 16), Row(check, release.Space(left: 8), discard, download.Space(left: 8), cancel))
            .Space(top: 16, bottom: 16);

        // Search can temporarily detach and reuse this row. Do not retain old settings pages.
        row.Loaded += (_, _) => { UpdateStatusChanged += Refresh; Refresh(); };
        row.Unloaded += (_, _) => UpdateStatusChanged -= Refresh;
        return row;

        void Refresh()
        {
            bool busy = _updateRequest != null || _transfer != null;
            bool downloading = _transfer != null && !_installing;
            bool ready = _downloaded != null;
            bool available = Version.TryParse(Options.LatestReleaseVersion, out var cached) &&
                GitHubReleases.IsUpgrade(cached, InstalledVersion);
            bool incomplete = _updateResult is { Status: ReleaseStatus.Available, Package: null };
            check.IsEnabled = !busy;
            check.Visibility = ready || _transfer != null ? Visibility.Collapsed : Visibility.Visible;
            release.Visibility = available && !busy && !ready ? Visibility.Visible : Visibility.Collapsed;
            discard.Visibility = ready && !busy ? Visibility.Visible : Visibility.Collapsed;
            download.Visibility = available && !busy && !incomplete ? Visibility.Visible : Visibility.Collapsed;
            string action = ready ? (_installed ? "重启并更新" : "安装新版") : "下载更新";
            download.Content = action;
            AutomationProperties.SetName(download, action);
            cancel.Visibility = track.Visibility = downloading ? Visibility.Visible : Visibility.Collapsed;
            fill.RenderTransform = new ScaleTransform(_downloadPercent / 100d, 1);
            label.Text = _updateError ?? (_installing ? "正在校验安装包…" :
                downloading ? $"正在下载更新  {_downloadPercent}%" :
                ready ? $"新版 {cached} 已就绪" :
                busy ? "正在检查更新…" : _updateResult?.Status switch
            {
                ReleaseStatus.Current => "当前已是最新版本",
                ReleaseStatus.NotPublished => "未找到公开的正式版",
                ReleaseStatus.RateLimited => "GitHub 请求次数已达上限，请稍后再试",
                ReleaseStatus.Unavailable => "暂时无法连接 GitHub，请稍后重试",
                ReleaseStatus.Invalid => "无法识别正式版信息，请稍后重试",
                _ when incomplete => $"新版 {cached} 的安装包或校验信息尚未就绪",
                _ when available => $"发现新版本 {cached}",
                _ => $"当前版本 {VersionLabel}"
            });
            detail.Text = ready ? (_installed ? "校验通过，更新后会自动重新打开播放器。" : "当前为免安装版，将打开安装向导，原目录保留。")
                : downloading && _updateResult?.Package is { } package ? $"LovisPlayer {package.Version}   ·   {package.Size / 1048576d:F1} MiB"
                : Options.LastUpdateCheckUtc is { } last
                ? $"GitHub · ByLovis/LovisPlayer    上次检查 {last.ToLocalTime():yyyy-MM-dd HH:mm}"
                : "GitHub · ByLovis/LovisPlayer";
        }
    }

    private void OpenGitHub(bool latestRelease)
    {
        // Never open an address from the release API response.
        string page = latestRelease ? GitHubReleases.ReleasePage : GitHubReleases.ProjectPage;
        try { Process.Start(new ProcessStartInfo(page) { UseShellExecute = true }); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Toast("无法打开 GitHub，请检查默认浏览器");
        }
    }
}
