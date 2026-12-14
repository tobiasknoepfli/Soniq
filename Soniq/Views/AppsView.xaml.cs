using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using Soniq.Audio;
using Soniq.Common;

namespace Soniq.Views;

public sealed class AppRow : ObservableObject
{
    private AudioApp _app;
    private string _outputText = "";
    private string _inputText = "";

    public AppRow(AudioApp app, ImageSource? icon)
    {
        _app = app;
        Icon = icon;
    }

    public AudioApp App
    {
        get => _app;
        set
        {
            _app = value;
            OnPropertyChanged(nameof(Name));
            OnPropertyChanged(nameof(Caption));
        }
    }

    public string Key => _app.Key;
    public string Name => _app.Name;
    public ImageSource? Icon { get; }
    public string Caption => string.Join(" · ", new[]
    {
        _app.IsPlaying ? "playing now" : "audio session open",
        _app.UsesMicrophone ? "uses the microphone" : null,
        _app.ProcessIds.Count > 1 ? $"{_app.ProcessIds.Count} processes" : null
    }.Where(s => s != null));

    public string OutputText { get => _outputText; set => Set(ref _outputText, value); }
    public string InputText { get => _inputText; set => Set(ref _inputText, value); }
}

public partial class AppsView : UserControl
{
    private readonly ObservableCollection<AppRow> _apps = new();
    private readonly Dictionary<string, ImageSource?> _icons = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _poll;
    private List<EndpointInfo> _outputs = new();
    private List<EndpointInfo> _inputs = new();
    private bool _loading;

    public AppsView()
    {
        InitializeComponent();
        AppList.ItemsSource = _apps;
        // New apps start playing all the time; poll gently while the tab is visible.
        _poll = new DispatcherTimer(TimeSpan.FromSeconds(4), DispatcherPriority.Background, (_, _) => _ = ReloadAsync(), Dispatcher);
        _poll.Stop();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) { _ = ReloadAsync(); _poll.Start(); }
            else _poll.Stop();
        };
    }

    public void OnDevicesChanged()
    {
        if (IsVisible) _ = ReloadAsync();
    }

    private async Task ReloadAsync()
    {
        if (_loading) return;
        _loading = true;
        try
        {
            UnsupportedBanner.Visibility = AppRouting.IsSupported ? Visibility.Collapsed : Visibility.Visible;
            ResetButton.IsEnabled = AppRouting.IsSupported;
            var (apps, outputs, inputs) = await Task.Run(() => (
                AppRouting.GetApps(),
                EndpointCatalog.Enumerate(DataFlow.Render, DeviceState.Active),
                EndpointCatalog.Enumerate(DataFlow.Capture, DeviceState.Active)));
            _outputs = outputs;
            _inputs = inputs;

            foreach (var gone in _apps.Where(r => apps.All(a => a.Key != r.Key)).ToList()) _apps.Remove(gone);
            for (int i = 0; i < apps.Count; i++)
            {
                var app = apps[i];
                var row = _apps.FirstOrDefault(r => r.Key == app.Key);
                if (row == null)
                {
                    row = new AppRow(app, IconFor(app.ExePath));
                    _apps.Insert(Math.Min(i, _apps.Count), row);
                }
                else
                {
                    row.App = app;
                    int index = _apps.IndexOf(row);
                    if (index != i && i < _apps.Count) _apps.Move(index, i);
                }
                row.OutputText = DeviceLabel(app.OutputId, _outputs);
                row.InputText = DeviceLabel(app.InputId, _inputs);
            }
            EmptyText.Visibility = _apps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            MainWindow.Current?.SetStatus("Could not list apps: " + ex.Message, true);
        }
        finally
        {
            _loading = false;
        }
    }

    private static string DeviceLabel(string? id, List<EndpointInfo> devices)
    {
        if (id == null) return "Windows default ▾";
        var device = devices.FirstOrDefault(d => d.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        return (device?.Name ?? "Disconnected device") + " ▾";
    }

    private void Output_Click(object sender, RoutedEventArgs e) => ShowPicker(sender, DataFlow.Render);
    private void Input_Click(object sender, RoutedEventArgs e) => ShowPicker(sender, DataFlow.Capture);

    private void ShowPicker(object sender, DataFlow flow)
    {
        if ((sender as FrameworkElement)?.DataContext is not AppRow row) return;
        var current = flow == DataFlow.Render ? row.App.OutputId : row.App.InputId;
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender };
        menu.Items.Add(MenuItemFor("Windows default", current == null, () => Apply(row, flow, null)));
        menu.Items.Add(new Separator());
        foreach (var d in flow == DataFlow.Render ? _outputs : _inputs)
            menu.Items.Add(MenuItemFor(d.Name, d.Id.Equals(current, StringComparison.OrdinalIgnoreCase), () => Apply(row, flow, d)));
        menu.IsOpen = true;
    }

    private static MenuItem MenuItemFor(string header, bool isChecked, Action onClick)
    {
        var item = new MenuItem { Header = header, IsCheckable = true, IsChecked = isChecked };
        item.Click += (_, _) => onClick();
        return item;
    }

    private async void Apply(AppRow row, DataFlow flow, EndpointInfo? device)
    {
        try
        {
            await Task.Run(() => AppRouting.SetAppDevice(row.App, flow, device?.Id));
            var what = flow == DataFlow.Render ? "plays on" : "records from";
            MainWindow.Current?.SetStatus($"{row.Name} now {what} {device?.Name ?? "the Windows default"}. Some apps switch after their next playback or call.");
        }
        catch (Exception ex)
        {
            MainWindow.Current?.SetStatus($"{row.Name}: {Describe(ex)}", true);
        }
        await ReloadAsync();
    }

    private async void Reset_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await Task.Run(AppRouting.ResetAll);
            MainWindow.Current?.SetStatus("All apps follow the Windows default devices again.");
        }
        catch (Exception ex)
        {
            MainWindow.Current?.SetStatus("Reset failed: " + Describe(ex), true);
        }
        await ReloadAsync();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = ReloadAsync();

    private static string Describe(Exception ex) => unchecked((uint)ex.HResult) switch
    {
        0x80070057 => "Windows refused this device for the app. Remote Desktop devices cannot be assigned per app, and the app must have audio open: start playback in it and try again.",
        _ => ex.Message
    };

    private ImageSource? IconFor(string? exePath)
    {
        if (exePath == null) return null;
        if (_icons.TryGetValue(exePath, out var cached)) return cached;
        ImageSource? image = null;
        try
        {
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
            if (icon != null)
            {
                var source = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                image = source;
            }
        }
        catch { }
        _icons[exePath] = image;
        return image;
    }
}
