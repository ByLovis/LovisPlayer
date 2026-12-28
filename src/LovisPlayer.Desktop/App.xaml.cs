namespace LovisPlayer.Desktop;

public partial class App : Application
{
    private PlayerServices? _services;
    private DesktopInstance? _instance;
    private MainWindow? _shell;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        if (e.Args is ["--caption-worker"])
        {
            Shutdown(await Task.Run(CaptionWorker.RunAsync));
            return;
        }
        if (e.Args is ["--check-install"])
        {
            Shutdown(await InstallationCheck.RunAsync());
            return;
        }
        try
        {
            // Resolve relative paths in this process before crossing the instance boundary.
            var files = OpenRequest.CommandLine(e.Args);
            _instance = await DesktopInstance.OpenAsync(files, Forward);
            if (_instance == null)
            {
                Shutdown(0);
                return;
            }

            _services = new PlayerServices();
            _shell = new MainWindow(_services);
            MainWindow = _shell;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            _shell.Show();
            if (files.Length != 0) Forward(files);
        }
        catch (Exception ex)
        {
            string problem = ex is TimeoutException or IOException && _instance == null
                ? "无法与已打开的播放器通信，请稍后重试。" : ServiceException.Describe(ex);
            MessageBox.Show("启动失败\n" + problem, "LovisPlayer", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private void Forward(string[] paths)
    {
        if (Dispatcher.HasShutdownStarted) throw new OperationCanceledException();
        var verified = OpenRequest.CommandLine(paths);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => _shell?.ReceiveLaunch(verified));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _services?.Dispose(); }
        finally { _instance?.Dispose(); }
        base.OnExit(e);
    }
}
