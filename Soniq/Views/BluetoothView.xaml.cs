using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using NAudio.CoreAudioApi;
using Soniq.Audio;
using Soniq.Bluetooth;
using Soniq.Common;
using Soniq.Troubleshooting;

namespace Soniq.Views;

public sealed class BluetoothDeviceViewModel : ObservableObject
{
    private BluetoothAudioDevice _device;
    private string _status = "";
    private bool _busy;

    public BluetoothDeviceViewModel(BluetoothAudioDevice device)
    {
        _device = device;
        ReconnectCommand = new AsyncCommand(() => Run(p => BluetoothAudio.ReconnectAsync(Device.ContainerId, p), quiet: 45), () => !_busy);
        ToggleCommand = new AsyncCommand(() =>
        {
            if (Device.AnyEndpointActive)
            {
                BluetoothGuard.UserDisconnected(Device.ContainerId);
                return Run(p => BluetoothAudio.DisconnectAsync(Device.ContainerId, p), quiet: 30);
            }
            return Run(p => BluetoothAudio.ConnectAsync(Device.ContainerId, p), quiet: 30);
        }, () => !_busy);
        HardResetCommand = new AsyncCommand(() => Run(p => BluetoothAudio.HardResetAsync(Device.ContainerId, p), quiet: 90), () => !_busy);
        MusicModeCommand = new AsyncCommand(() => Run(_ => BluetoothAudio.SetMusicModeAsync(Device.ContainerId, !Device.MusicMode), quiet: 20),
            () => !_busy && Device.CanToggleMusicMode);
    }

    public event EventHandler? Finished;

    public BluetoothAudioDevice Device
    {
        get => _device;
        set
        {
            _device = value;
            foreach (var name in new[] { nameof(Name), nameof(StateText), nameof(StateBrush), nameof(Profiles), nameof(ToggleText),
                                         nameof(HasBattery), nameof(BatteryText), nameof(BatteryBrush), nameof(MusicModeText), nameof(CanToggleMusicMode) })
                OnPropertyChanged(name);
        }
    }

    public Guid ContainerId => _device.ContainerId;
    public string Name => _device.Name;
    public bool IsBusy => _busy;
    public string StateText => _busy ? "WORKING" : _device.AnyEndpointActive ? "CONNECTED" : "DISCONNECTED";
    public Brush StateBrush => _busy ? StatusBrushes.Info : _device.AnyEndpointActive ? StatusBrushes.Pass : StatusBrushes.Neutral;
    public string ToggleText => _device.AnyEndpointActive ? "Disconnect" : "Connect";

    public bool HasBattery => _device.Battery != null;
    public string BatteryText => _device.Battery is int b ? $"🔋 {b}%" : "";
    public Brush BatteryBrush => _device.Battery switch { <= 15 => StatusBrushes.Fail, <= 30 => StatusBrushes.Warn, _ => StatusBrushes.Neutral };

    public bool CanToggleMusicMode => _device.CanToggleMusicMode;
    public string MusicModeText => _device.MusicMode ? "♫ Music quality: on" : "♫ Music quality: off";

    public IEnumerable<string> Profiles => _device.Endpoints.Select(e =>
    {
        var kind = e.Flow == DataFlow.Capture
            ? "🎙 Microphone (hands-free)"
            : e.IsHandsFree ? "🎧 Headset output (hands-free)" : "🎧 Stereo output";
        var defaults = e.IsDefault ? " · default" : e.IsDefaultCommunications ? " · default for calls" : "";
        var state = e.State == DeviceState.Disabled && BluetoothAudioDevice.IsCallProfile(e)
            ? "off (music quality)"
            : e.StateText.ToLowerInvariant();
        return $"{kind}: {state}{defaults}";
    });

    public string Status
    {
        get => _status;
        private set
        {
            if (Set(ref _status, value)) OnPropertyChanged(nameof(HasStatus));
        }
    }

    public bool HasStatus => !string.IsNullOrEmpty(_status);

    public ICommand ReconnectCommand { get; }
    public ICommand ToggleCommand { get; }
    public ICommand HardResetCommand { get; }
    public ICommand MusicModeCommand { get; }

    private async Task Run(Func<IProgress<string>, Task<BluetoothResult>> action, int quiet)
    {
        BluetoothGuard.Suppress(ContainerId, TimeSpan.FromSeconds(quiet));
        _busy = true;
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(StateBrush));
        var progress = new UiProgress<string>(s => Status = s);
        try
        {
            var result = await action(progress);
            Status = (result.Success ? "✓ " : "✕ ") + result.Message;
            MainWindow.Current?.SetStatus($"{Name}: {result.Message}", !result.Success);
        }
        catch (Exception ex)
        {
            Status = "✕ " + ex.Message;
        }
        finally
        {
            _busy = false;
            OnPropertyChanged(nameof(StateText));
            OnPropertyChanged(nameof(StateBrush));
            CommandManager.InvalidateRequerySuggested();
            Finished?.Invoke(this, EventArgs.Empty);
        }
    }
}

public partial class BluetoothView : UserControl
{
    private readonly ObservableCollection<BluetoothDeviceViewModel> _devices = new();
    private bool _loaded;
    private bool _reloading;

    public BluetoothView()
    {
        InitializeComponent();
        DeviceList.ItemsSource = _devices;
    }

    public void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        _ = ReloadAsync();
    }

    public void OnDevicesChanged()
    {
        if (_loaded) _ = ReloadAsync();
    }

    private async Task ReloadAsync()
    {
        if (_reloading) return;
        _reloading = true;
        try
        {
            var radio = await BluetoothAudio.GetRadioStatusAsync();
            RadioBanner.Visibility = radio is RadioStatus.Off or RadioStatus.NoAdapter ? Visibility.Visible : Visibility.Collapsed;
            RadioOnButton.Visibility = radio == RadioStatus.Off ? Visibility.Visible : Visibility.Collapsed;
            RadioRestartButton.IsEnabled = radio == RadioStatus.On;
            RadioText.Text = radio == RadioStatus.Off
                ? "Bluetooth is turned off. Your headsets cannot connect."
                : "No Bluetooth adapter found on this PC (or its driver is not working).";

            var devices = await BluetoothAudio.GetDevicesAsync();
            foreach (var gone in _devices.Where(vm => devices.All(d => d.ContainerId != vm.ContainerId) && !vm.IsBusy).ToList())
                _devices.Remove(gone);
            foreach (var d in devices)
            {
                var existing = _devices.FirstOrDefault(vm => vm.ContainerId == d.ContainerId);
                if (existing != null)
                {
                    existing.Device = d;
                }
                else
                {
                    var vm = new BluetoothDeviceViewModel(d);
                    vm.Finished += (_, _) => _ = ReloadAsync();
                    _devices.Add(vm);
                }
            }
            EmptyText.Visibility = _devices.Count == 0 && radio != RadioStatus.NoAdapter ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            MainWindow.Current?.SetStatus("Could not list Bluetooth devices: " + ex.Message, true);
        }
        finally
        {
            _reloading = false;
        }
    }

    private async void RadioOn_Click(object sender, RoutedEventArgs e)
    {
        var result = await BluetoothAudio.SetRadioAsync(true);
        MainWindow.Current?.SetStatus(result.Message, !result.Success);
        await Task.Delay(1500);
        await ReloadAsync();
    }

    private async void RestartRadio_Click(object sender, RoutedEventArgs e)
    {
        RadioRestartButton.IsEnabled = false;
        var result = await BluetoothAudio.RestartRadioAsync(new UiProgress<string>(s => MainWindow.Current?.SetStatus(s)));
        MainWindow.Current?.SetStatus(result.Message, !result.Success);
        await Task.Delay(3000);
        await ReloadAsync();
    }

    private void Settings_Click(object sender, RoutedEventArgs e) => Repairs.OpenBluetoothSettings();

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = ReloadAsync();
}
