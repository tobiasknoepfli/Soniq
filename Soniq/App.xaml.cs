using System.Windows;
using System.Windows.Threading;

namespace Soniq;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Keep the app alive: a failing audio call should never take the whole tool down.
        MessageBox.Show($"Unexpected error:\n\n{e.Exception.Message}", "Soniq", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }
}
