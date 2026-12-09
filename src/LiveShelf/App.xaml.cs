using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace LiveShelf;

public partial class App : Application
{
    private static readonly Lazy<ImageSource> CachedWindowIcon = new(() =>
    {
        var frame = BitmapFrame.Create(
            new Uri("pack://application:,,,/Nook;component/Assets/nook.ico", UriKind.Absolute),
            BitmapCreateOptions.None,
            BitmapCacheOption.OnLoad);
        frame.Freeze();
        return frame;
    });

    internal static ImageSource WindowIcon => CachedWindowIcon.Value;

    private MultiMonitorShelfManager? _coordinator;
    private SingleInstance? _instance;
    private TrayIcon? _tray;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += App_DispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
        TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;

        // Must come first: a second instance would otherwise restore the first one's shelved windows.
        _instance = SingleInstance.TryAcquire();
        if (_instance is null)
        {
            SingleInstance.SignalShow();
            Shutdown();
            return;
        }

        ShelvedWindowRegistry.RestoreRegisteredWindows();
        SettingsService.Initialize();
        _coordinator = new MultiMonitorShelfManager();
        _coordinator.Start();
        _tray = new TrayIcon(_coordinator.Window!);
        _instance.Listen(
            () => Dispatcher.BeginInvoke(() => _tray?.ShowDock()),
            () => Dispatcher.BeginInvoke(() => Shutdown())); // the installer signals this
    }

    private static void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        CrashLogger.Log(e.Exception);

        if (Current.MainWindow is MainWindow window)
        {
            window.ReportRuntimeError(e.Exception);
        }

        (Current as App)?._coordinator?.RestoreAll();

        e.Handled = true;
        Current.Shutdown(1);
    }

    private static void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception exception)
        {
            CrashLogger.Log(exception);
        }

        ShelvedWindowRegistry.RestoreRegisteredWindows();
    }

    private static void TaskScheduler_UnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        CrashLogger.Log(e.Exception);
        e.SetObserved();

        var app = Current;
        if (app is null)
        {
            ShelvedWindowRegistry.RestoreRegisteredWindows();
            return;
        }

        app.Dispatcher.BeginInvoke(() =>
        {
            if (app.MainWindow is MainWindow window)
            {
                window.ReportRuntimeError(e.Exception);
            }

            (app as App)?._coordinator?.RestoreAll();
        });
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _tray = null;
        _coordinator?.Dispose();

        base.OnExit(e);
    }
}
