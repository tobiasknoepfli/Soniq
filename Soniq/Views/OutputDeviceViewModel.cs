using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using NAudio.CoreAudioApi;
using Soniq.Audio;
using Soniq.Common;
using Soniq.Troubleshooting;

namespace Soniq.Views;

/// <summary>One speaker/headphone card on the Speaker test tab.</summary>
public sealed class OutputDeviceViewModel : ObservableObject
{
    private EndpointInfo _endpoint;
    private OutputInfo? _info;
    private double _level;
    private string _status = "";
    private Severity? _verdict;
    private string _metrics = "";
    private bool _busy;
    private CancellationTokenSource? _cts;
    private Fix? _fix;
    private bool _fixing;

    public OutputDeviceViewModel(EndpointInfo endpoint)
    {
        _endpoint = endpoint;
        QuickCheckCommand = new AsyncCommand(() => RunQuickCheckAsync(), () => !_busy && _endpoint.IsActive);
        HearingCheckCommand = new AsyncCommand(RunHearingCheckAsync, () => !_busy && _endpoint.IsActive);
        ChannelsCommand = new AsyncCommand(RunChannelsAsync, () => !_busy && _endpoint.IsActive);
        SweepCommand = new AsyncCommand(RunSweepAsync, () => !_busy && _endpoint.IsActive);
        StopCommand = new RelayCommand(() => _cts?.Cancel(), () => _busy && _cts != null);
        FixCommand = new AsyncCommand(RunFixAsync, () => _fix != null && !_fixing && !_busy);
        _status = endpoint.IsActive ? "Not tested yet" : StateHint(endpoint);
        RefreshInfo();
    }

    public string Id => _endpoint.Id;
    public string Name => _endpoint.Name;
    public EndpointInfo Endpoint => _endpoint;
    public bool IsDefault => _endpoint.IsDefault;
    public bool IsBluetooth => _endpoint.IsBluetooth;
    public bool IsMuted => _info?.Muted == true;
    public bool IsBusy => _busy;

    public string Subtitle
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(_endpoint.DeviceName)) parts.Add(_endpoint.DeviceName);
            parts.Add(_endpoint.StateText);
            if (_info != null)
            {
                parts.Add(_info.Muted ? "muted" : $"volume {_info.Volume * 100:0}%");
                parts.Add($"{_info.LayoutText}, {_info.SampleRate / 1000.0:0.#} kHz");
            }
            return string.Join(" · ", parts);
        }
    }

    /// <summary>Speaker chips for the channel test; the one playing is highlighted.</summary>
    public ObservableCollection<ChannelChip> Channels { get; } = new();
    public bool HasChannels => Channels.Count > 1;

    public double Level { get => _level; private set => Set(ref _level, value); }
    public string StatusText { get => _status; private set => Set(ref _status, value); }
    public string Metrics { get => _metrics; private set => Set(ref _metrics, value); }
    public ObservableCollection<string> Findings { get; } = new();

    public bool HasResult => _verdict != null;
    public string VerdictText => _verdict switch
    {
        Severity.Pass or Severity.Info => "WORKS",
        Severity.Warning => "CHECK",
        Severity.Fail => "FAILED",
        _ => ""
    };
    public Brush VerdictBrush => _verdict == null ? StatusBrushes.Neutral : StatusBrushes.For(_verdict == Severity.Info ? Severity.Pass : _verdict.Value);

    public bool HasFix => _fix != null;
    public string FixText => _fixing ? "Fixing…" : _fix?.ButtonText ?? "";

    public ICommand QuickCheckCommand { get; }
    public ICommand HearingCheckCommand { get; }
    public ICommand ChannelsCommand { get; }
    public ICommand SweepCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand FixCommand { get; }

    public void Update(EndpointInfo endpoint)
    {
        bool stateChanged = endpoint.State != _endpoint.State;
        _endpoint = endpoint;
        if (stateChanged && !_busy)
        {
            StatusText = endpoint.IsActive ? "Not tested yet" : StateHint(endpoint);
            if (!endpoint.IsActive) SetResult(null, null);
        }
        RefreshInfo();
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(IsDefault));
        OnPropertyChanged(nameof(IsBluetooth));
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>Re-reads volume, mute and format (cheap; called after device notifications and fixes).</summary>
    public void RefreshInfo()
    {
        _info = _endpoint.IsActive ? OutputTester.Inspect(_endpoint.Id) : null;
        if (_info != null && (Channels.Count != _info.Channels || Channels.Select(c => c.Name).Except(_info.ChannelNames).Any()))
        {
            Channels.Clear();
            foreach (var name in _info.ChannelNames) Channels.Add(new ChannelChip(name));
            OnPropertyChanged(nameof(HasChannels));
        }
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(IsMuted));
        if (!_busy) _ = SetFix(ChooseFix());
    }

    private static string StateHint(EndpointInfo e) => e.State switch
    {
        DeviceState.Disabled => "Disabled in Windows. Enable it in the Sound control panel (Troubleshoot tab → Sound panel).",
        DeviceState.Unplugged when e.IsBluetooth => "Bluetooth device not connected. Connect it on the Bluetooth tab.",
        DeviceState.Unplugged => "Nothing plugged in (no headphones or speakers detected on this jack).",
        _ => e.StateText
    };

    // ---------------------------------------------------------------- tests

    public async Task<OutputTestResult?> RunQuickCheckAsync()
    {
        if (!Begin("🔊 Playing a short tone and listening to what Windows sends…")) return null;
        try
        {
            var result = await OutputTester.QuickCheckAsync(Id, OnLevel, _cts!.Token);
            RefreshInfo();
            SetResult(result, AddSetupFindings(result.Findings, result.Started));
            return result;
        }
        finally { End(); }
    }

    private async Task RunHearingCheckAsync()
    {
        var mic = EndpointCatalog.Enumerate(DataFlow.Capture, DeviceState.Active)
            .OrderByDescending(m => m.IsDefault)
            .FirstOrDefault();
        if (mic == null)
        {
            StatusText = "No working microphone to listen with. Connect one, or use the channel test and listen yourself.";
            return;
        }
        if (_info?.Muted == true || _info?.Volume < 0.1f)
        {
            StatusText = "The device is muted or very quiet; fix the volume first, otherwise the microphone cannot hear anything.";
            return;
        }
        if (!Begin($"🎙 Playing three tones and listening with '{mic.Name}'… keep the room quiet.")) return;
        try
        {
            var result = await OutputTester.HearingCheckAsync(Id, mic.Id, OnLevel, _cts!.Token);
            SetResult(result, AddSetupFindings(result.Findings, result.Started));
        }
        finally { End(); }
    }

    private async Task RunChannelsAsync()
    {
        if (!Begin("Playing each speaker in turn: check that the sound comes from where the name says.")) return;
        try
        {
            await OutputTester.PlayChannelsAsync(Id, ch => Ui(() =>
            {
                for (int i = 0; i < Channels.Count; i++) Channels[i].IsActive = i == ch;
                if (ch >= 0 && ch < Channels.Count) StatusText = $"▶ {Channels[ch].Name}: does the sound come from there?";
            }), _cts!.Token);
            StatusText = Channels.Count == 2
                ? "Done. If left and right were swapped, the cable/headphones are on the wrong way round or the driver's speaker setup is wrong."
                : "Done. A silent or misplaced speaker points at wiring, or the speaker setup in the Sound control panel (Configure).";
        }
        catch (OperationCanceledException) { StatusText = "Channel test stopped."; }
        catch (Exception ex) { StatusText = "Channel test failed: " + OutputTester.DescribeError(ex); }
        finally
        {
            foreach (var c in Channels) c.IsActive = false;
            End();
        }
    }

    private async Task RunSweepAsync()
    {
        if (!Begin("Sweep 20 Hz → 20 kHz: listen for where the sound starts and fades, and for rattles.")) return;
        try
        {
            await OutputTester.PlaySweepAsync(Id, f => Ui(() =>
            {
                if (f <= 0) return;
                StatusText = $"♪ {(f >= 1000 ? $"{f / 1000:0.0} kHz" : $"{f:0} Hz")}: " + f switch
                {
                    < 60 => "deep bass (small speakers and laptops stay silent here)",
                    < 250 => "bass",
                    < 4000 => "voice range: everything should play this clearly",
                    < 12000 => "treble",
                    _ => "very high treble (many adults no longer hear this)"
                };
                Level = Math.Clamp(Math.Log10(f / 20) / 3, 0, 1);
            }), _cts!.Token);
            StatusText = "Sweep done. Buzzing or rattling at one spot means a loose part or a damaged speaker.";
        }
        catch (OperationCanceledException) { StatusText = "Sweep stopped."; }
        catch (Exception ex) { StatusText = "Sweep failed: " + OutputTester.DescribeError(ex); }
        finally { End(); }
    }

    /// <summary>Adds what Windows settings say (mute, volume, default, Bluetooth call mode) to a test result.</summary>
    private List<Finding> AddSetupFindings(List<Finding> findings, bool started)
    {
        var list = new List<Finding>(findings);
        if (!started) return list;
        if (_info?.Muted == true)
            list.Add(new Finding(Severity.Fail, "Muted in Windows: you will hear nothing."));
        else if (_info != null && _info.Volume < 0.05f)
            list.Add(new Finding(Severity.Warning, $"Volume is at {_info.Volume * 100:0}%: practically inaudible."));
        if (_endpoint.IsHandsFree)
            list.Add(new Finding(Severity.Warning, "Bluetooth hands-free (call) mode: phone-call sound quality. Music sounds bad until no app uses the headset microphone."));
        if (!_endpoint.IsDefault)
            list.Add(new Finding(Severity.Info, "Not the default output: most apps play somewhere else."));
        return list;
    }

    private Fix? ChooseFix()
    {
        if (!_endpoint.IsActive || _info == null) return null;
        if (_info.Muted) return new Fix("Unmute", () => Repairs.UnmuteAsync(Id));
        if (_info.Volume < 0.05f) return new Fix("Volume to 50%", () => SetVolumeAsync(0.5f));
        if (_verdict == Severity.Fail && !string.IsNullOrEmpty(_endpoint.DriverInstanceId))
            return new Fix("Restart driver", () => Repairs.RestartDeviceAsync(_endpoint.DriverInstanceId!, _endpoint.DeviceName), needsAdmin: true);
        if (!_endpoint.IsDefault) return new Fix("Make default", () => Task.Run(() =>
        {
            AudioDefaults.SetDefault(Id);
            return $"'{Name}' is now the default output.";
        }));
        return null;
    }

    private Task<string> SetVolumeAsync(float level) => Task.Run(() =>
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDevice(Id);
        device.AudioEndpointVolume.Mute = false;
        device.AudioEndpointVolume.MasterVolumeLevelScalar = level;
        return $"Volume set to {level * 100:0}%.";
    });

    private async Task RunFixAsync()
    {
        if (_fix == null) return;
        var fix = _fix;
        _fixing = true;
        OnPropertyChanged(nameof(FixText));
        try
        {
            var message = await fix.Run();
            StatusText = "✔ " + message;
            MainWindow.Current?.SetStatus(message);
        }
        catch (Exception ex)
        {
            StatusText = "Fix failed: " + ex.Message;
            MainWindow.Current?.SetStatus("Fix failed: " + ex.Message, true);
        }
        finally
        {
            _fixing = false;
            RefreshInfo();
            OnPropertyChanged(nameof(FixText));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    // ---------------------------------------------------------------- plumbing

    private bool Begin(string status)
    {
        if (_busy || !_endpoint.IsActive) return false;
        Playback.Stop();
        _cts = new CancellationTokenSource();
        _busy = true;
        OnPropertyChanged(nameof(IsBusy));
        StatusText = status;
        CommandManager.InvalidateRequerySuggested();
        return true;
    }

    private void End()
    {
        _busy = false;
        _cts?.Dispose();
        _cts = null;
        Level = 0;
        OnPropertyChanged(nameof(IsBusy));
        _ = SetFix(ChooseFix());
        CommandManager.InvalidateRequerySuggested();
    }

    private void SetResult(OutputTestResult? result, List<Finding>? findings)
    {
        Findings.Clear();
        if (result == null)
        {
            _verdict = null;
            Metrics = "";
        }
        else
        {
            findings ??= result.Findings;
            _verdict = findings.Max(f => f.Severity);
            var main = findings.Where(f => f.Severity == _verdict).Select(f => f.Text).First();
            StatusText = main;
            foreach (var f in findings.Where(f => f.Text != main)) Findings.Add("• " + f.Text);
            Metrics = result.MetricsText;
        }
        OnPropertyChanged(nameof(HasResult));
        OnPropertyChanged(nameof(VerdictText));
        OnPropertyChanged(nameof(VerdictBrush));
    }

    private bool SetFix(Fix? fix)
    {
        _fix = fix;
        OnPropertyChanged(nameof(HasFix));
        OnPropertyChanged(nameof(FixText));
        return fix != null;
    }

    private void OnLevel(float peak)
    {
        var db = peak <= 1e-6 ? -120 : 20 * Math.Log10(peak);
        Ui(() => Level = Math.Clamp((db + 60) / 60, 0, 1));
    }

    private static void Ui(Action action) => Application.Current?.Dispatcher.BeginInvoke(action);
}

public sealed class ChannelChip(string name) : ObservableObject
{
    private bool _active;
    public string Name { get; } = name;
    public bool IsActive { get => _active; set => Set(ref _active, value); }
}
