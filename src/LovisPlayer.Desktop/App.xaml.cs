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
            _instance = await DesktopInstance.OpenAsync(files, Forward, instanceId: "FnTV-PR1");
            if (_instance == null)
            {
                Shutdown(0);
                return;
            }

            _services = new PlayerServices(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LovisPlayer-FnTV-PR1"));
            DispatcherUnhandledException += (_, args) => LogFault(args.Exception);
            AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTask;
            _shell = new MainWindow(_services) { Title = "LovisPlayer · 飞牛影视测试版 1 (PR #1)" };
            MainWindow = _shell;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            _shell.Show();
            if (files.Length != 0) Forward(files);
        }
        catch (Exception ex)
        {
            _services?.Log.Write(DiagnosticEvent.UnhandledError, error: ex);
            string problem = ex is TimeoutException or IOException && _instance == null
                ? "无法与已打开的播放器通信，请稍后重试。" : ServiceException.Describe(ex);
            MessageBox.Show("启动失败\n" + problem, "LovisPlayer", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private void OnUnobservedTask(object? sender, UnobservedTaskExceptionEventArgs args) =>
        _services?.Log.Write(DiagnosticEvent.UnhandledError, error: args.Exception.GetBaseException());

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs args) =>
        LogFault(args.ExceptionObject as Exception);

    private void LogFault(Exception? error)
    {
        // A terminating process may never reach OnExit. Never mask or handle the original fault.
        if (_services?.Log is not { Enabled: true } log) return;
        try
        {
            log.Write(DiagnosticEvent.UnhandledError, error: error);
            log.FlushAsync().Wait(250);
        }
        catch (Exception) { }
    }

    private void Forward(string[] paths)
    {
        if (Dispatcher.HasShutdownStarted) throw new OperationCanceledException();
        var verified = OpenRequest.CommandLine(paths);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => _shell?.ReceiveLaunch(verified));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        TaskScheduler.UnobservedTaskException -= OnUnobservedTask;
        AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
        try { _services?.Dispose(); }
        finally { _instance?.Dispose(); }
        base.OnExit(e);
    }
}
