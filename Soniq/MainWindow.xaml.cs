using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Soniq.Audio;
using Soniq.Common;

namespace Soniq;

public partial class MainWindow : Window
{
    private static readonly SolidColorBrush NormalStatus = new(Color.FromRgb(100, 116, 139));
    private static readonly SolidColorBrush ErrorStatus = new(Color.FromRgb(239, 68, 68));
    private static readonly SolidColorBrush MutedIndicator = new(Color.FromRgb(239, 68, 68));

    private AudioDeviceWatcher? _watcher;
    private GlobalHotkey? _muteHotkey;
    private TrayIcon? _tray;
    private MuteOverlay? _overlay;
    private DispatcherTimer? _muteSync;
    private bool _exiting;
    private bool _trayHintShown;
    private readonly Dictionary<RadioButton, FrameworkElement> _tabs = new();

    public MainWindow()
    {
        InitializeComponent();
        _tabs[SwitchTab] = SwitchView;
        _tabs[AppsTab] = AppsView;
        _tabs[TestTab] = TestView;
        _tabs[SpeakerTab] = SpeakerView;
        _tabs[CallTab] = CallCheckView;
        _tabs[FixTab] = TroubleshootView;
        _tabs[BluetoothTab] = BluetoothView;
        _tabs[SettingsTab] = SettingsView;
        SourceInitialized += (_, _) => Initialize();
    }

    public static MainWindow? Current => Application.Current?.MainWindow as MainWindow;

    /// <summary>Runs once the window handle exists, also when Soniq starts hidden in the tray.</summary>
    private void Initialize()
    {
        _watcher = new AudioDeviceWatcher(Dispatcher);
        _watcher.Changed += (_, _) =>
        {
            MicMute.Sync();
            Bluetooth.BluetoothGuard.OnDevicesChanged();
            SwitchView.OnDevicesChanged();
            AppsView.OnDevicesChanged();
            TestView.OnDevicesChanged();
            SpeakerView.OnDevicesChanged();
            CallCheckView.OnDevicesChanged();
            TroubleshootView.OnDevicesChanged();
            BluetoothView.OnDevicesChanged();
        };

        _tray = new TrayIcon();
        _tray.OpenRequested += (_, _) => ShowFromTray();
        _tray.MuteRequested += (_, _) => ToggleMicMute();
        _tray.ExitRequested += (_, _) => ExitApp();

        _muteHotkey = new GlobalHotkey(HwndSource.FromHwnd(new WindowInteropHelper(this).Handle), 0x5301);
        _muteHotkey.Pressed += (_, _) => ToggleMicMute();
        ApplyHotkey();

        MicMute.StateChanged += (_, _) => Dispatcher.BeginInvoke(OnMuteChanged);
        // Notice mutes/unmutes made elsewhere (keyboard mute key, Sound settings) while Soniq's mute is on.
        _muteSync = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => MicMute.Sync(), Dispatcher);

        Bluetooth.BluetoothGuard.Status += (message, isError) => Dispatcher.BeginInvoke(() =>
        {
            SetStatus(message, isError);
            if (!IsVisible && !message.EndsWith("…")) _tray?.ShowBalloon("Bluetooth", message);
        });
        Bluetooth.BluetoothGuard.OnDevicesChanged(); // first snapshot of who is connected
        OnMuteChanged();
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        Activate();
        Focus();
    }

    // ---------------------------------------------------------------- mic mute

    public void ToggleMicMute()
    {
        try
        {
            MicMute.Toggle();
        }
        catch (Exception ex)
        {
            SetStatus("Could not change the microphone mute: " + ex.Message, true);
        }
    }

    private void OnMuteChanged()
    {
        bool muted = MicMute.IsMuted;
        var hotkey = GlobalHotkey.Describe(AppSettings.Current.MuteHotkeyModifiers, AppSettings.Current.MuteHotkeyKey);
        _tray?.SetMuted(muted, hotkey);
        MuteIndicator.Content = muted ? "🔇" : "🎙";
        MuteIndicator.Foreground = muted ? MutedIndicator : (Brush)FindResource("MutedBrush");
        MuteIndicator.ToolTip = (muted ? "Microphone muted: click to unmute" : "Mute microphone") + (hotkey == "Off" ? "" : $" ({hotkey})");

        if (AppSettings.Current.ShowMuteOverlay)
        {
            if (muted)
            {
                _overlay ??= new MuteOverlay();
                _overlay.ShowMuted();
            }
            else if (_overlay?.IsVisible == true)
            {
                _overlay.FlashLive();
            }
        }
        else
        {
            _overlay?.Hide();
        }
    }

    public void ApplyHotkey()
    {
        if (_muteHotkey == null) return;
        var s = AppSettings.Current;
        bool ok = _muteHotkey.Register(s.MuteHotkeyModifiers, s.MuteHotkeyKey);
        SettingsView.ShowHotkeyResult(ok);
        OnMuteChanged();
    }

    public void SuspendHotkey() => _muteHotkey?.Unregister();

    private void MuteIndicator_Click(object sender, RoutedEventArgs e) => ToggleMicMute();

    // ---------------------------------------------------------------- window / tray

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private void ExitApp()
    {
        _exiting = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exiting && AppSettings.Current.CloseToTray)
        {
            e.Cancel = true;
            Hide();
            if (!_trayHintShown)
            {
                _trayHintShown = true;
                _tray?.ShowBalloon("Soniq keeps running", "The mute shortcut still works. Right-click the tray icon to exit.");
            }
            return;
        }
        base.OnClosing(e);
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        Playback.Stop();
        _muteSync?.Stop();
        _muteHotkey?.Dispose();
        _watcher?.Dispose();
        _tray?.Dispose();
        _overlay?.Close();
        // Never leave the user's microphones muted behind their back.
        if (MicMute.IsMuted)
        {
            try { MicMute.SetMuted(false); } catch { }
        }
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
        if (_tabs.Count == 0) return; // during InitializeComponent
        foreach (var (tab, view) in _tabs)
            view.Visibility = tab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (sender == TestTab) TestView.EnsureLoaded();
        if (sender == SpeakerTab) SpeakerView.EnsureLoaded();
        if (sender == CallTab) CallCheckView.EnsureLoaded();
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
