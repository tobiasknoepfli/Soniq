using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Soniq.Audio;

namespace Soniq;

public partial class MainWindow : Window
{
    private static readonly SolidColorBrush NormalStatus = new(Color.FromRgb(100, 116, 139));
    private static readonly SolidColorBrush ErrorStatus = new(Color.FromRgb(239, 68, 68));

    private AudioDeviceWatcher? _watcher;

    public MainWindow()
    {
        InitializeComponent();
    }

    public static MainWindow? Current => Application.Current?.MainWindow as MainWindow;

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        Activate();
        Focus();
        _watcher = new AudioDeviceWatcher(Dispatcher);
        _watcher.Changed += (_, _) =>
        {
            SwitchView.OnDevicesChanged();
            TestView.OnDevicesChanged();
            SpeakerView.OnDevicesChanged();
            TroubleshootView.OnDevicesChanged();
            BluetoothView.OnDevicesChanged();
        };
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        Playback.Stop();
        _watcher?.Dispose();
    }

    public void SetStatus(string message, bool isError = false)
    {
        StatusText.Text = message;
        StatusText.Foreground = isError ? ErrorStatus : NormalStatus;
    }

    /// <summary>Jumps to the troubleshooter with the given microphone selected.</summary>
    public void OpenTroubleshooter(string endpointId, bool runNow)
    {
        FixTab.IsChecked = true;
        TroubleshootView.Select(endpointId, runNow);
    }

    public void OpenBluetooth() => BluetoothTab.IsChecked = true;

    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (SwitchView == null) return; // during InitializeComponent
        SwitchView.Visibility = SwitchTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        TestView.Visibility = TestTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SpeakerView.Visibility = SpeakerTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        TroubleshootView.Visibility = FixTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        BluetoothView.Visibility = BluetoothTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (sender == TestTab) TestView.EnsureLoaded();
        if (sender == SpeakerTab) SpeakerView.EnsureLoaded();
        if (sender == FixTab) TroubleshootView.EnsureLoaded();
        if (sender == BluetoothTab) BluetoothView.EnsureLoaded();
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is ButtonBase) return;
        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            return;
        }
        DragMove();
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
