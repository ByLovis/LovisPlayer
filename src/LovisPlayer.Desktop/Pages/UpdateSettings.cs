using System.Diagnostics;
using System.Windows.Automation;

namespace LovisPlayer.Desktop;

public partial class MainWindow
{
    private static readonly Version InstalledVersion = Version.Parse(Endpoints.ClientVersion);
    private CancellationTokenSource? _updateRequest;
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
        if (_closed || _updateRequest != null) return;
        using var request = new CancellationTokenSource();
        _updateRequest = request;
        _automaticUpdate = automatic;
        UpdateStatusChanged?.Invoke();
        try
        {
            var result = await GitHubReleases.CheckAsync(_app.UpdatesHttp, InstalledVersion, request.Token);
            if (_closed || request.IsCancellationRequested) return;
            _updateResult = result;
            Options.LastUpdateCheckUtc = DateTimeOffset.UtcNow;
            if (result.Status is ReleaseStatus.Available or ReleaseStatus.Current or ReleaseStatus.NotPublished)
                Options.LatestReleaseVersion = result.Latest?.ToString();
            _app.Save();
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

    private FrameworkElement UpdateSettings()
    {
        var label = Txt("", 14, "Text", true, wrap: true);
        AutomationProperties.SetLiveSetting(label, AutomationLiveSetting.Polite);
        var detail = Txt("", 12.5, "Muted", wrap: true);
        var check = Btn("检查更新", () => _ = CheckForUpdatesAsync(automatic: false), "SoftAction");
        var release = Btn("查看发布页", () => OpenGitHub(latestRelease: true), "Primary");
        var info = Column(label, detail.Space(top: 4));
        info.VerticalAlignment = VerticalAlignment.Center;
        var row = Sides(info.Space(right: 16), Row(check, release.Space(left: 8))).Space(top: 16, bottom: 16);

        // Search can temporarily detach and reuse this row. Do not retain old settings pages.
        row.Loaded += (_, _) => { UpdateStatusChanged += Refresh; Refresh(); };
        row.Unloaded += (_, _) => UpdateStatusChanged -= Refresh;
        return row;

        void Refresh()
        {
            bool busy = _updateRequest != null;
            bool available = Version.TryParse(Options.LatestReleaseVersion, out var cached) && cached > InstalledVersion;
            check.IsEnabled = !busy;
            release.Visibility = available && !busy ? Visibility.Visible : Visibility.Collapsed;
            label.Text = busy ? "正在检查更新…" : _updateResult?.Status switch
            {
                ReleaseStatus.Current => "当前已是最新版本",
                ReleaseStatus.NotPublished => "未找到公开的正式版",
                ReleaseStatus.RateLimited => "GitHub 请求次数已达上限，请稍后再试",
                ReleaseStatus.Unavailable => "暂时无法连接 GitHub，请稍后重试",
                ReleaseStatus.Invalid => "无法识别正式版信息，请稍后重试",
                _ when available => $"发现新版本 {cached}",
                _ => $"当前版本 {InstalledVersion}"
            };
            detail.Text = Options.LastUpdateCheckUtc is { } last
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
