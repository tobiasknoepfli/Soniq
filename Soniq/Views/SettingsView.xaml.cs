using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Soniq.Audio;
using Soniq.Common;

namespace Soniq.Views;

public partial class SettingsView : UserControl
{
    private bool _loading;

    public SettingsView()
    {
        InitializeComponent();
        MicMute.StateChanged += (_, _) => Dispatcher.BeginInvoke(UpdateMuteButton);
        Load();
    }

    private static AppSettings S => AppSettings.Current;

    private void Load()
    {
        _loading = true;
        HotkeyBox.Text = GlobalHotkey.Describe(S.MuteHotkeyModifiers, S.MuteHotkeyKey);
        OverlayCheck.IsChecked = S.ShowMuteOverlay;
        TrayCheck.IsChecked = S.CloseToTray;
        AutoReconnectCheck.IsChecked = S.BluetoothAutoReconnect;
        try { AutostartCheck.IsChecked = AppSettings.StartWithWindows; } catch { AutostartCheck.IsEnabled = false; }
        UpdateMuteButton();
        _loading = false;
    }

    /// <summary>Called by the main window after it tried to register the shortcut.</summary>
    public void ShowHotkeyResult(bool registered)
    {
        HotkeyStatus.Text = S.MuteHotkeyKey == 0
            ? "No shortcut. Mute from here or from the tray icon."
            : registered
                ? $"Press {HotkeyBox.Text} anywhere to mute or unmute."
                : $"{HotkeyBox.Text} is already used by another app. Pick a different combination.";
        HotkeyStatus.Foreground = registered || S.MuteHotkeyKey == 0 ? StatusBrushesMuted : Troubleshooting.StatusBrushes.Fail;
    }

    private static readonly System.Windows.Media.Brush StatusBrushesMuted = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x94, 0xA3, 0xB8));

    private void UpdateMuteButton() =>
        MuteButton.Content = MicMute.IsMuted ? "🎙 Unmute microphone" : "🔇 Mute microphone";

    private void Mute_Click(object sender, RoutedEventArgs e) => MainWindow.Current?.ToggleMicMute();

    private void HotkeyBox_GotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // Free the shortcut while recording, otherwise pressing the current one would mute instead.
        MainWindow.Current?.SuspendHotkey();
        HotkeyBox.Text = "Press keys…";
    }

    private void HotkeyBox_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        HotkeyBox.Text = GlobalHotkey.Describe(S.MuteHotkeyModifiers, S.MuteHotkeyKey);
        MainWindow.Current?.ApplyHotkey();
    }

    private void HotkeyBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.Escape or Key.Tab)
        {
            Keyboard.ClearFocus();
            return;
        }
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            return; // wait for the actual key

        uint mods = 0;
        var m = Keyboard.Modifiers;
        if (m.HasFlag(ModifierKeys.Control)) mods |= GlobalHotkey.ModControl;
        if (m.HasFlag(ModifierKeys.Alt)) mods |= GlobalHotkey.ModAlt;
        if (m.HasFlag(ModifierKeys.Shift)) mods |= GlobalHotkey.ModShift;
        if (m.HasFlag(ModifierKeys.Windows)) mods |= GlobalHotkey.ModWin;
        bool isFunctionKey = key is >= Key.F1 and <= Key.F24 || key == Key.Pause;
        if (mods == 0 && !isFunctionKey)
        {
            HotkeyBox.Text = "Add Ctrl, Alt, Shift or Win";
            return;
        }
        S.MuteHotkeyModifiers = mods;
        S.MuteHotkeyKey = KeyInterop.VirtualKeyFromKey(key);
        S.Save();
        HotkeyBox.Text = GlobalHotkey.Describe(mods, S.MuteHotkeyKey);
        Keyboard.ClearFocus(); // applies the new shortcut
        MainWindow.Current?.Focus();
    }

    private void HotkeyOff_Click(object sender, RoutedEventArgs e)
    {
        S.MuteHotkeyKey = 0;
        S.Save();
        HotkeyBox.Text = "Off";
        MainWindow.Current?.ApplyHotkey();
    }

    private void Option_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        S.ShowMuteOverlay = OverlayCheck.IsChecked == true;
        S.CloseToTray = TrayCheck.IsChecked == true;
        S.BluetoothAutoReconnect = AutoReconnectCheck.IsChecked == true;
        S.Save();
    }

    private void Autostart_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        try
        {
            AppSettings.StartWithWindows = AutostartCheck.IsChecked == true;
        }
        catch (Exception ex)
        {
            AutostartCheck.IsChecked = !AutostartCheck.IsChecked;
            MainWindow.Current?.SetStatus("Could not change autostart: " + ex.Message, true);
        }
    }
}
