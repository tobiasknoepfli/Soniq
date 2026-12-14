using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using NAudio.CoreAudioApi;
using Soniq.Audio;
using Soniq.Common;
using Soniq.Troubleshooting;

namespace Soniq.Views;

public partial class TroubleshootView : UserControl
{
    private sealed record DeviceRow(EndpointInfo Endpoint)
    {
        public string Name => Endpoint.Name;
        public string Caption => Endpoint.StateText + (Endpoint.IsDefault ? " · Default" : "") + (Endpoint.IsBluetooth ? " · Bluetooth" : "");
    }

    private readonly ObservableCollection<CheckResult> _results = new();
    private bool _loaded;
    private bool _running;
    private CancellationTokenSource? _cts;
    private EndpointInfo? _lastTarget;

    public TroubleshootView()
    {
        InitializeComponent();
        ResultList.ItemsSource = _results;
    }

    public void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        Reload(null);
    }

    public void OnDevicesChanged()
    {
        if (_loaded && !_running) Reload((DeviceList.SelectedItem as DeviceRow)?.Endpoint.Id);
    }

    public void Select(string endpointId, bool runNow)
    {
        _loaded = true;
        Reload(endpointId);
        if (runNow && !_running) _ = RunAsync();
    }

    private void Reload(string? selectId)
    {
        var endpoints = EndpointCatalog.Enumerate(DataFlow.Capture);
        DeviceList.ItemsSource = endpoints.Select(e => new DeviceRow(e)).ToList();
        var rows = (List<DeviceRow>)DeviceList.ItemsSource;
        DeviceList.SelectedItem = rows.FirstOrDefault(r => r.Endpoint.Id == selectId)
                                  ?? rows.FirstOrDefault(r => r.Endpoint.IsDefault)
                                  ?? rows.FirstOrDefault();
    }

    private void Run_Click(object sender, RoutedEventArgs e)
    {
        if (_running) _cts?.Cancel();
        else _ = RunAsync();
    }

    private async Task RunAsync()
    {
        _running = true;
        _cts = new CancellationTokenSource();
        RunButton.Content = "■ Stop";
        FixAllButton.IsEnabled = CopyButton.IsEnabled = false;
        IntroText.Visibility = Visibility.Collapsed;
        PhaseBanner.Visibility = Visibility.Visible;
        _results.Clear();

        _lastTarget = (DeviceList.SelectedItem as DeviceRow)?.Endpoint;
        HeaderText.Text = _lastTarget != null ? $"Results for {_lastTarget.Name}" : "Results";
        var report = new UiProgress<CheckResult>(r => _results.Add(r));
        var phase = new UiProgress<string>(p => PhaseText.Text = p);
        try
        {
            await Troubleshooter.RunAsync(_lastTarget?.Id, report, phase, _cts.Token);
            var problems = _results.Count(r => r.NeedsAttention);
            PhaseText.Text = problems == 0
                ? "✓ No problems found."
                : $"{problems} problem{(problems == 1 ? "" : "s")} found." + (_results.Any(r => r.CanFix) ? " Use the buttons to fix them." : "");
            MainWindow.Current?.SetStatus(PhaseText.Text, problems > 0);
        }
        catch (OperationCanceledException)
        {
            PhaseText.Text = "Stopped.";
        }
        catch (Exception ex)
        {
            PhaseText.Text = "The troubleshooter hit an error: " + ex.Message;
        }
        finally
        {
            _running = false;
            RunButton.Content = "▶ Run troubleshooter";
            FixAllButton.IsEnabled = _results.Any(r => r.CanFix && r.NeedsAttention);
            CopyButton.IsEnabled = _results.Count > 0;
        }
    }

    private async void Fix_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not CheckResult check || _running) return;
        if (await ApplyAsync(check)) await RerunAfterFixAsync();
    }

    private async void FixAll_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        FixAllButton.IsEnabled = false;
        bool any = false;
        // Most fundamental first: the result list is already ordered services → privacy → device → signal.
        foreach (var check in _results.Where(r => r.CanFix && r.NeedsAttention).ToList())
            any |= await ApplyAsync(check);
        if (any) await RerunAfterFixAsync();
    }

    private async Task<bool> ApplyAsync(CheckResult check)
    {
        if (check.Fix == null) return false;
        check.IsFixing = true;
        check.Outcome = "Working…";
        try
        {
            check.Outcome = "✓ " + await check.Fix.Run();
            check.IsFixed = true;
            MainWindow.Current?.SetStatus(check.Outcome);
            return true;
        }
        catch (OperationCanceledException ex)
        {
            check.Outcome = string.IsNullOrEmpty(ex.Message) ? "Cancelled." : ex.Message;
            return false;
        }
        catch (Exception ex)
        {
            check.Outcome = "✕ " + ex.Message;
            return false;
        }
        finally
        {
            check.IsFixing = false;
        }
    }

    private async Task RerunAfterFixAsync()
    {
        PhaseText.Text = "Fix applied. Checking again…";
        await Task.Delay(1200);
        Reload(_lastTarget?.Id);
        await RunAsync();
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(Troubleshooter.BuildReport(_lastTarget, _results));
            MainWindow.Current?.SetStatus("Report copied to the clipboard.");
        }
        catch (Exception ex)
        {
            MainWindow.Current?.SetStatus("Could not copy: " + ex.Message, true);
        }
    }

    private async void RestartAudio_Click(object sender, RoutedEventArgs e) =>
        await Tool(Repairs.RestartAudioServicesAsync);

    private async void Rescan_Click(object sender, RoutedEventArgs e) =>
        await Tool(Repairs.RescanHardwareAsync);

    private void SoundPanel_Click(object sender, RoutedEventArgs e) => Repairs.OpenRecordingDevices();

    private void Privacy_Click(object sender, RoutedEventArgs e) => Repairs.OpenPrivacySettings();

    private static async Task Tool(Func<Task<string>> action)
    {
        MainWindow.Current?.SetStatus("Working…");
        try
        {
            MainWindow.Current?.SetStatus(await action());
        }
        catch (Exception ex)
        {
            MainWindow.Current?.SetStatus(ex is OperationCanceledException ? "Cancelled." : ex.Message, true);
        }
    }
}
