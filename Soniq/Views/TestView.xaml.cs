using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using NAudio.CoreAudioApi;
using Soniq.Audio;

namespace Soniq.Views;

public partial class TestView : UserControl
{
    private readonly ObservableCollection<InputDeviceViewModel> _devices = new();
    private bool _loaded;
    private bool _testingAll;

    public TestView()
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
        if (_loaded && !_testingAll) _ = ReloadAsync();
    }

    private async Task ReloadAsync()
    {
        var endpoints = await Task.Run(() => EndpointCatalog.Enumerate(DataFlow.Capture));
        // Update in place so running tests and results survive device notifications.
        foreach (var gone in _devices.Where(d => endpoints.All(e => e.Id != d.Id)).ToList())
        {
            gone.StopMonitor();
            _devices.Remove(gone);
        }
        for (int i = 0; i < endpoints.Count; i++)
        {
            var e = endpoints[i];
            var existing = _devices.FirstOrDefault(d => d.Id == e.Id);
            if (existing == null)
            {
                _devices.Insert(Math.Min(i, _devices.Count), new InputDeviceViewModel(e));
            }
            else
            {
                existing.Update(e);
                var index = _devices.IndexOf(existing);
                if (index != i && i < _devices.Count) _devices.Move(index, i);
            }
        }
        EmptyText.Visibility = _devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSummary();
    }

    private void UpdateSummary(string? prefix = null)
    {
        int active = _devices.Count(d => d.Endpoint.IsActive);
        int inactive = _devices.Count - active;
        var text = $"{active} connected input{(active == 1 ? "" : "s")}" + (inactive > 0 ? $", {inactive} disabled/unplugged" : "") + ".";
        SummaryText.Text = prefix != null ? prefix + " " + text : text;
    }

    private async void TestAll_Click(object sender, RoutedEventArgs e)
    {
        if (_testingAll) return;
        _testingAll = true;
        TestAllButton.IsEnabled = false;
        try
        {
            var targets = _devices.Where(d => d.Endpoint.IsActive && !d.IsBusy).ToList();
            int ok = 0, warn = 0, fail = 0, n = 0;
            foreach (var device in targets)
            {
                n++;
                MainWindow.Current?.SetStatus($"Testing {n}/{targets.Count}: {device.Name}");
                var result = await device.RunTestAsync(TestMode.Ambient);
                switch (result?.Verdict)
                {
                    case Severity.Pass or Severity.Info: ok++; break;
                    case Severity.Warning: warn++; break;
                    case Severity.Fail: fail++; break;
                }
            }
            var summary = $"Tested {targets.Count}: {ok} working, {warn} with issues, {fail} failed.";
            MainWindow.Current?.SetStatus(summary, fail > 0);
            UpdateSummary(summary);
        }
        finally
        {
            _testingAll = false;
            TestAllButton.IsEnabled = true;
        }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = ReloadAsync();
}
