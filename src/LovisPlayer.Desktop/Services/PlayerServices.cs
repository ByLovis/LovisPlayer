namespace LovisPlayer.Desktop.Services;

internal sealed class PlayerServices : IDisposable
{
    private string? _lastSaveWarning;
    public SettingsStore Store { get; }
    public DiagnosticLog Log { get; }
    public PlayerSettings Settings => Store.Value;
    public HttpClient Http { get; }
    public HttpClient CommentsHttp { get; }
    private HttpClient? _updatesHttp;
    public HttpClient UpdatesHttp => _updatesHttp ??= Endpoints.Client(TimeSpan.FromSeconds(10));
    private readonly HttpClient _translationHttp;
    public SubtitleTranslator Translator { get; }
    public SubtitleModelCatalog SubtitleModels { get; }
    public SubtitleCache SubtitleCache { get; }
    public FileLibrary Files { get; }
    internal Func<MediaRelay> CreateRelay { get; init; } = () => new MediaRelay();
    public ArtCache Art { get; }
    public PikPakArtwork PikPakArt { get; }
    public event Action<string>? Notification;
    public EmbyClient? Emby { get; private set; }

    public PlayerServices(string? directory = null, HttpClient? http = null, HttpClient? commentsHttp = null,
        HttpClient? updatesHttp = null, HttpClient? translationHttp = null)
    {
        Http = http ?? Endpoints.Client();
        _updatesHttp = updatesHttp;
        // A separate connection pool prevents the comment service from inheriting media credentials.
        CommentsHttp = commentsHttp ?? Endpoints.Client(TimeSpan.FromSeconds(45));
        _translationHttp = translationHttp ?? Endpoints.Client(TimeSpan.FromMinutes(2));
        Store = new(directory);
        SnapshotProgress();
        Log = new(Store.DirectoryPath, Settings.DiagnosticLoggingEnabled);
        Log.Write(DiagnosticEvent.AppStarted);
        if (Store.LoadWarning != null) Log.Write(DiagnosticEvent.SettingsError);
        Translator = new(_translationHttp, Log);
        SubtitleModels = new(_translationHttp);
        SubtitleCache = new(Path.Combine(Store.DirectoryPath, "translations"));
        Files = new(Http, SaveCredentialsAsync);
        Art = new(Path.Combine(Store.DirectoryPath, "art"));
        PikPakArt = new(Files, Art, http);
        if (Settings.ActiveSource is { Kind: SourceKind.Emby } server)
            Emby = ClientFor(server);
    }

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<LibrarySource, EmbyClient> _clients = new();

    private Task SaveCredentialsAsync(LibrarySource source)
    {
        // Token rotation can originate from a background artwork or range request. Serialize the
        // profile on the UI thread and ignore callbacks from replaced or disconnected accounts.
        void Persist() { if (Settings.Sources.Contains(source)) Save(); }
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
            return dispatcher.InvokeAsync(Persist).Task;
        Persist();
        return Task.CompletedTask;
    }

    // Background metadata requests must never enumerate the mutable UI history.
    private volatile HistoryEntry[]? _localProgress;
    private void SnapshotProgress() =>
        _localProgress = Settings.ReportProgress ? null : Settings.History.ToArray();

    public EmbyClient ClientFor(LibrarySource source) =>
        _clients.GetValue(source, s => new(Http, s, Settings.DeviceId, verifySavedSession: true,
            localFnTvHistory: () => _localProgress));

    public void Select(LibrarySource? server)
    {
        if (server != null && server.Kind != SourceKind.Emby) throw new ArgumentException("请选择 Emby 媒体库。");
        if (server != null) _clients.Remove(server);
        Emby = server == null ? null : ClientFor(server);
        Settings.ActiveSourceId = server?.Key;
        Save();
    }

    // Lifetime is limited to the final report, on the same dispatcher as the player.
    // Match by client instance as well as item ID so an account switch never inherits a seek.
    private sealed record FinalReport(EmbyClient Client, string Item, double Resume, Task Stop);
    private readonly List<FinalReport> _finalReports = [];

    internal double? PendingResume(EmbyClient client, string item) =>
        _finalReports.LastOrDefault(r => r.Client == client && r.Item == item)?.Resume;

    internal Task? PendingStop(EmbyClient client) => _finalReports.LastOrDefault(r => r.Client == client)?.Stop;

    internal async Task StopReportingAsync(EmbyClient client, string item, ProgressReporter reporter,
        ProgressState state, bool interrupted)
    {
        var history = new HistoryEntry { Seconds = state.Position, Duration = state.Duration, Interrupted = interrupted };
        var report = new FinalReport(client, item, history.Resume, reporter.StopAsync(state));
        _finalReports.Add(report);
        try { await report.Stop; }
        finally { _finalReports.Remove(report); }
    }

    public void Save()
    {
        SnapshotProgress();
        string? warning = null;
        try { Store.Save(); }
        catch (SettingsWriteException e) { warning = e.Message; }
        catch (Exception e) when (e is IOException or System.Security.Cryptography.CryptographicException or UnauthorizedAccessException)
        {
            warning = "无法保存设置，本次更改未写入。请检查文件占用和目录权限。";
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or ArgumentException)
        {
            warning = "设置数据无效或正在更新，本次更改未保存。";
        }

        // Playback ticks and window shutdown can both request a save. Repeat a warning only after recovery.
        if (Interlocked.Exchange(ref _lastSaveWarning, warning) != warning && warning != null)
        {
            Log.Write(DiagnosticEvent.SettingsError);
            Notification?.Invoke(warning);
        }
    }

    public void Dispose()
    {
        Art.Dispose();
        PikPakArt.Dispose();
        Http.Dispose();
        CommentsHttp.Dispose();
        _updatesHttp?.Dispose();
        _translationHttp.Dispose();
        Log.Write(DiagnosticEvent.AppExit);
        Log.Dispose();
    }
}
