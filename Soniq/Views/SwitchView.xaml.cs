using System.Windows;
using System.Windows.Controls;
using NAudio.CoreAudioApi;
using Soniq.Audio;

namespace Soniq.Views;

/// <summary>The original Soniq quick switcher: pick an output or input and it becomes the default.</summary>
public partial class SwitchView : UserControl
{
    private bool _loading;

    public SwitchView()
    {
        InitializeComponent();
        Loaded += (_, _) => LoadDevices();
    }

    public void OnDevicesChanged() => LoadDevices();

    private void LoadDevices()
    {
        _loading = true;
        try
        {
            Fill(OutputDevicesList, DataFlow.Render);
            Fill(InputDevicesList, DataFlow.Capture);
            Status("Devices loaded");
        }
        catch (Exception ex)
        {
            Status("Error loading devices: " + ex.Message, true);
        }
        finally
        {
            _loading = false;
        }
    }

    private static void Fill(ListBox list, DataFlow flow)
    {
        var selected = (list.SelectedItem as DeviceListItem)?.Id;
        list.Items.Clear();
        foreach (var e in EndpointCatalog.Enumerate(flow, DeviceState.Active))
        {
            var item = new DeviceListItem(e.Id, e.IsDefault ? "[Default] " + e.Name : e.Name, e);
            list.Items.Add(item);
            if (item.Id == selected) list.SelectedItem = item;
        }
    }

    private void Switch(DeviceListItem item)
    {
        try
        {
            AudioDefaults.SetDefault(item.Id);
            Status((item.Endpoint.Flow == DataFlow.Render ? "Output: " : "Input: ") + item.Endpoint.Name);
            LoadDevices();
        }
        catch (Exception ex)
        {
            Status("Error switching device: " + ex.Message, true);
        }
    }

    private void OutputDevicesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        SetOutputButton.IsEnabled = OutputDevicesList.SelectedItem != null;
        if (!_loading && e.AddedItems.Count > 0 && OutputDevicesList.SelectedItem is DeviceListItem item)
            Dispatcher.BeginInvoke(() => Switch(item));
    }

    private void InputDevicesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        SetInputButton.IsEnabled = TestInputButton.IsEnabled = InputDevicesList.SelectedItem != null;
        if (!_loading && e.AddedItems.Count > 0 && InputDevicesList.SelectedItem is DeviceListItem item)
            Dispatcher.BeginInvoke(() => Switch(item));
    }

    private void SetOutputDefault_Click(object sender, RoutedEventArgs e)
    {
        if (OutputDevicesList.SelectedItem is DeviceListItem item) Switch(item);
    }

    private void SetInputDefault_Click(object sender, RoutedEventArgs e)
    {
        if (InputDevicesList.SelectedItem is DeviceListItem item) Switch(item);
    }

    private void TestInput_Click(object sender, RoutedEventArgs e)
    {
        if (InputDevicesList.SelectedItem is DeviceListItem item) MainWindow.Current?.OpenTroubleshooter(item.Id, runNow: true);
    }

    private void RefreshDevices_Click(object sender, RoutedEventArgs e) => LoadDevices();

    private static void Status(string text, bool error = false) => MainWindow.Current?.SetStatus(text, error);
}
