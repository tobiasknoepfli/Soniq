using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NAudio.CoreAudioApi;
using Soniq.Audio;
using Soniq.Common;
using Soniq.Troubleshooting;

namespace Soniq.Views;

public partial class CallCheckView : UserControl
{
    private static readonly Brush WorkingBrush = new SolidColorBrush(Color.FromRgb(0x17, 0x25, 0x54));
    private static readonly Brush ReadyBrush = new SolidColorBrush(Color.FromRgb(0x14, 0x53, 0x2D));
    private static readonly Brush WarnBrush = new SolidColorBrush(Color.FromRgb(0x71, 0x3F, 0x12));
    private static readonly Brush FailBrush = new SolidColorBrush(Color.FromRgb(0x7F, 0x1D, 0x1D));

    private readonly ObservableCollection<CheckResult> _results = new();
    private List<EndpointInfo> _outputs = new();
    private List<EndpointInfo> _mics = new();
    private EndpointInfo? _output;
    private EndpointInfo? _mic;
    private bool _userPickedOutput;
    private bool _userPickedMic;
    private bool _running;
    private CancellationTokenSource? _cts;

    public CallCheckView()
    {
        InitializeComponent();
        ResultList.ItemsSource = _results;
    }

    private bool _loaded;

    public void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        _ = LoadDevicesAsync();
    }

    public void OnDevicesChanged()
    {
        if (_loaded && !_running) _ = LoadDevicesAsync();
    }

    private async Task LoadDevicesAsync()
    {
        _outputs = await Task.Run(() => EndpointCatalog.Enumerate(DataFlow.Render, DeviceState.Active));
        _mics = await Task.Run(() => EndpointCatalog.Enumerate(DataFlow.Capture, DeviceState.Active));
        _output = Keep(_output, _outputs, _userPickedOutput) ?? CallCheck.DefaultOutput(_outputs);
        _mic = Keep(_mic, _mics, _userPickedMic) ?? CallCheck.DefaultMicrophone(_mics);
        OutputButton.Content = Label(_output, "no speaker found");
        MicButton.Content = Label(_mic, "no microphone found");
    }

    private static EndpointInfo? Keep(EndpointInfo? current, List<EndpointInfo> list, bool userPicked) =>
        userPicked && current != null ? list.FirstOrDefault(e => e.Id == current.Id) : null;

    private static string Label(EndpointInfo? e, string none) => e == null ? none : e.Name + " ▾";

    private void Picker_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        bool isOutput = sender == OutputButton;
        var list = isOutput ? _outputs : _mics;
        var current = isOutput ? _output : _mic;
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender };
        foreach (var endpoint in list)
        {
            var item = new MenuItem
            {
                Header = endpoint.Name + (endpoint.IsDefaultCommunications ? "  (call default)" : endpoint.IsDefault ? "  (default)" : ""),
                IsCheckable = true,
                IsChecked = endpoint.Id == current?.Id
            };
            item.Click += (_, _) =>
            {
                if (isOutput) { _output = endpoint; _userPickedOutput = true; OutputButton.Content = Label(endpoint, ""); }
                else { _mic = endpoint; _userPickedMic = true; MicButton.Content = Label(endpoint, ""); }
            };
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = "No connected devices", IsEnabled = false });
        menu.IsOpen = true;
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
        OutputButton.IsEnabled = MicButton.IsEnabled = false;
        FixAllButton.Visibility = CopyButton.Visibility = Visibility.Collapsed;
        _results.Clear();
        await LoadDevicesAsync();
        SetBanner(WorkingBrush, "Checking…", "");
        try
        {
            await CallCheck.RunAsync(_output, _mic,
                new UiProgress<CheckResult>(_results.Add),
                new UiProgress<string>(s => BannerTitle.Text = s),
                _cts.Token);
            ShowVerdict();
        }
        catch (OperationCanceledException)
        {
            SetBanner(WorkingBrush, "Call check stopped.", "");
        }
        catch (Exception ex)
        {
            SetBanner(FailBrush, "The call check could not finish.", ex.Message);
        }
        finally
        {
            _running = false;
            RunButton.Content = "▶ Start call check";
            OutputButton.IsEnabled = MicButton.IsEnabled = true;
        }
    }

    private void ShowVerdict()
    {
        var worst = _results.Count == 0 ? Severity.Pass : _results.Max(r => r.Status);
        var problems = _results.Where(r => r.NeedsAttention).ToList();
        switch (worst)
        {
            case Severity.Fail:
                SetBanner(FailBrush, "✕ Not ready for a call", problems.First(r => r.Status == Severity.Fail).Detail);
                break;
            case Severity.Warning:
                SetBanner(WarnBrush, "! Ready, with something to check",
                    $"{problems.Count} warning{(problems.Count == 1 ? "" : "s")} below. You can join, but the other side may not hear you well.");
                break;
            default:
                SetBanner(ReadyBrush, "✓ Ready for your call", $"Speaker: {_output?.Name}  ·  Microphone: {_mic?.Name}");
                break;
        }
        FixAllButton.Visibility = _results.Any(r => r.CanFix && r.NeedsAttention) ? Visibility.Visible : Visibility.Collapsed;
        CopyButton.Visibility = Visibility.Visible;
        MainWindow.Current?.SetStatus(BannerTitle.Text.TrimStart('✓', '✕', '!', ' '), worst == Severity.Fail);
    }

    private void SetBanner(Brush background, string title, string text)
    {
        Banner.Visibility = Visibility.Visible;
        Banner.Background = background;
        BannerTitle.Text = title;
        BannerText.Text = text;
        BannerText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void Fix_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not CheckResult check || _running) return;
        if (await ApplyAsync(check)) await RerunAsync();
    }

    private async void FixAll_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        FixAllButton.IsEnabled = false;
        bool any = false;
        foreach (var check in _results.Where(r => r.CanFix && r.NeedsAttention).ToList())
            any |= await ApplyAsync(check);
        FixAllButton.IsEnabled = true;
        if (any) await RerunAsync();
    }

    private static async Task<bool> ApplyAsync(CheckResult check)
    {
        if (check.Fix == null) return false;
        check.IsFixing = true;
        check.Outcome = "Working…";
        try
        {
            check.Outcome = "✓ " + await check.Fix.Run();
            check.IsFixed = true;
            return true;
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

    private async Task RerunAsync()
    {
        SetBanner(WorkingBrush, "Fix applied. Checking again…", "");
        await Task.Delay(1200);
        await RunAsync();
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Soniq call check, {DateTime.Now:yyyy-MM-dd HH:mm}");
        sb.AppendLine($"Speaker: {_output?.Name ?? "(none)"}");
        sb.AppendLine($"Microphone: {_mic?.Name ?? "(none)"}");
        sb.AppendLine($"Result: {BannerTitle.Text}");
        sb.AppendLine();
        foreach (var r in _results) sb.AppendLine(r.ReportLine);
        try
        {
            Clipboard.SetText(sb.ToString());
            MainWindow.Current?.SetStatus("Report copied to the clipboard.");
        }
        catch (Exception ex)
        {
            MainWindow.Current?.SetStatus("Could not copy: " + ex.Message, true);
        }
    }
}
