using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Soniq;

public partial class App : Application
{
    private const string InstanceName = "Soniq.SingleInstance";
    private Mutex? _instanceMutex;
    private EventWaitHandle? _showSignal;

    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // One Soniq at a time: a second start (e.g. from the Start menu while it runs in the tray) brings the first one up.
        _instanceMutex = new Mutex(true, InstanceName, out bool first);
        if (!first)
        {
            try { EventWaitHandle.OpenExisting(InstanceName + ".Show").Set(); } catch { }
            Shutdown();
            return;
        }
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, InstanceName + ".Show");
        ThreadPool.RegisterWaitForSingleObject(_showSignal,
            (_, _) => Dispatcher.BeginInvoke(() => (MainWindow as MainWindow)?.ShowFromTray()), null, Timeout.Infinite, false);

        ShutdownMode = ShutdownMode.OnMainWindowClose;
        var window = new MainWindow();
        MainWindow = window;
        if (e.Args.Contains("--tray", StringComparer.OrdinalIgnoreCase))
            new WindowInteropHelper(window).EnsureHandle(); // start hidden: tray icon and shortcut only
        else
            window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _showSignal?.Dispose();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Keep the app alive: a failing audio call should never take the whole tool down.
        MessageBox.Show($"Unexpected error:\n\n{e.Exception.Message}", "Soniq", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }
}
