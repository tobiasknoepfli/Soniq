using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Soniq.Audio;
using Soniq.Common;
using Soniq.Troubleshooting;

namespace Soniq.Views;

/// <summary>One microphone card on the Mic test tab.</summary>
public sealed class InputDeviceViewModel : ObservableObject
{
    private EndpointInfo _endpoint;
    private double _level;
    private string _status = "";
    private MicTestResult? _result;
    private bool _busy;
    private bool _monitoring;
    private bool _playing;
    private CancellationTokenSource? _cts;

    public InputDeviceViewModel(EndpointInfo endpoint)
    {
        _endpoint = endpoint;
        SpeakTestCommand = new AsyncCommand(() => RunTestAsync(TestMode.Speech), () => !_busy && Endpoint.IsActive);
        MonitorCommand = new RelayCommand(() => _ = ToggleMonitorAsync(), () => _monitoring || (!_busy && Endpoint.IsActive));
        PlayCommand = new RelayCommand(() => _ = PlayAsync(), () => _playing || (_result?.Recording != null && !_busy));
        TroubleshootCommand = new AsyncCommand(() =>
        {
            MainWindow.Current?.OpenTroubleshooter(Endpoint.Id, runNow: true);
            return Task.CompletedTask;
        });
        _status = endpoint.IsActive ? "Not tested yet" : StateHint(endpoint);
    }

    public EndpointInfo Endpoint
    {
        get => _endpoint;
        private set
        {
            _endpoint = value;
            OnPropertyChanged(nameof(Endpoint));
            OnPropertyChanged(nameof(Subtitle));
            OnPropertyChanged(nameof(IsDefault));
            OnPropertyChanged(nameof(IsBluetooth));
        }
    }

    public string Id => _endpoint.Id;
    public string Name => _endpoint.Name;
    public bool IsDefault => _endpoint.IsDefault;
    public bool IsBluetooth => _endpoint.IsBluetooth;

    public string Subtitle
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(_endpoint.DeviceName)) parts.Add(_endpoint.DeviceName);
            parts.Add(_endpoint.StateText);
            if (_endpoint.IsDefaultCommunications && !_endpoint.IsDefault) parts.Add("default for calls");
            return string.Join(" · ", parts);
        }
    }

    public double Level
    {
        get => _level;
        private set => Set(ref _level, value);
    }

    public string StatusText
    {
        get => _status;
        private set => Set(ref _status, value);
    }

    public bool IsBusy
    {
        get => _busy;
        private set => Set(ref _busy, value);
    }

    public string MonitorText => _monitoring ? "■ Stop" : "Live meter";
    public string PlayText => _playing ? "■ Stop" : "▶ Play back";

    public MicTestResult? Result
    {
        get => _result;
        private set
        {
            _result = value;
            OnPropertyChanged(nameof(Result));
            OnPropertyChanged(nameof(HasResult));
            OnPropertyChanged(nameof(VerdictText));
            OnPropertyChanged(nameof(VerdictBrush));
            OnPropertyChanged(nameof(Metrics));
            OnPropertyChanged(nameof(Findings));
            OnPropertyChanged(nameof(LevelBrush));
        }
    }

    public bool HasResult => _result != null;
    public string VerdictText => _result?.Verdict switch
    {
        Severity.Pass => "WORKS",
        Severity.Info => "WORKS",
        Severity.Warning => "ISSUES",
        Severity.Fail => "FAILED",
        _ => ""
    };
    public Brush VerdictBrush => _result == null ? StatusBrushes.Neutral : StatusBrushes.For(_result.Verdict == Severity.Info ? Severity.Pass : _result.Verdict);
    public Brush LevelBrush => _result?.ClipPercent > 0.1 ? StatusBrushes.Warn : StatusBrushes.Pass;
    public string Metrics => _result?.MetricsText ?? "";
    public IEnumerable<string> Findings => _result?.Findings.Skip(1).Select(f => "• " + f.Text) ?? Enumerable.Empty<string>();

    public ICommand SpeakTestCommand { get; }
    public ICommand MonitorCommand { get; }
    public ICommand PlayCommand { get; }
    public ICommand TroubleshootCommand { get; }

    public void Update(EndpointInfo endpoint)
    {
        bool stateChanged = endpoint.State != _endpoint.State;
        Endpoint = endpoint;
        if (stateChanged && !_busy)
        {
            StatusText = endpoint.IsActive ? "Not tested yet" : StateHint(endpoint);
            if (!endpoint.IsActive) Result = null;
        }
        CommandManager.InvalidateRequerySuggested();
    }

    private static string StateHint(EndpointInfo e) => e.State switch
    {
        NAudio.CoreAudioApi.DeviceState.Disabled => "Disabled in Windows: run the troubleshooter to enable it.",
        NAudio.CoreAudioApi.DeviceState.Unplugged when e.IsBluetooth => "Bluetooth device not connected.",
        NAudio.CoreAudioApi.DeviceState.Unplugged => "Nothing plugged into this input.",
        _ => e.StateText
    };

    /// <summary>Speech test (with countdown) or quick ambient test.</summary>
    public async Task<MicTestResult?> RunTestAsync(TestMode mode)
    {
        if (_busy || !Endpoint.IsActive) return null;
        IsBusy = true;
        Playback.Stop();
        var seconds = mode == TestMode.Speech ? 5 : 2;
        using var countdown = new CancellationTokenSource();
        try
        {
            _ = Countdown(mode, seconds, countdown.Token);
            var result = await MicTester.RunAsync(Endpoint.Id, TimeSpan.FromSeconds(seconds), mode, OnLevel, keepRecording: mode == TestMode.Speech);
            countdown.Cancel();
            Result = result;
            StatusText = result.Summary;
            return result;
        }
        finally
        {
            countdown.Cancel();
            Level = 0;
            IsBusy = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private async Task Countdown(TestMode mode, int seconds, CancellationToken token)
    {
        try
        {
            for (int s = seconds; s > 0 && !token.IsCancellationRequested; s--)
            {
                StatusText = mode == TestMode.Speech ? $"🎙 Recording: say something… {s}" : $"Listening… {s}";
                await Task.Delay(1000, token);
            }
            if (!token.IsCancellationRequested) StatusText = "Analysing…";
        }
        catch (OperationCanceledException) { }
    }

    private async Task ToggleMonitorAsync()
    {
        if (_monitoring)
        {
            _cts?.Cancel();
            return;
        }
        _monitoring = true;
        IsBusy = true;
        OnPropertyChanged(nameof(MonitorText));
        _cts = new CancellationTokenSource();
        StatusText = "Live: speak and watch the meter.";
        var monitorTask = MicTester.RunAsync(Endpoint.Id, Timeout.InfiniteTimeSpan, TestMode.Ambient, OnLevel, keepRecording: false, cancel: _cts.Token);
        try
        {
            var result = await monitorTask;
            StatusText = result.Started ? "Live meter stopped." : result.Summary;
            if (!result.Started) Result = result;
        }
        finally
        {
            _monitoring = false;
            IsBusy = false;
            Level = 0;
            OnPropertyChanged(nameof(MonitorText));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public void StopMonitor() => _cts?.Cancel();

    private async Task PlayAsync()
    {
        if (_playing)
        {
            Playback.Stop();
            return;
        }
        if (_result?.Recording == null) return;
        _playing = true;
        OnPropertyChanged(nameof(PlayText));
        try
        {
            StatusText = "Playing back your recording on the default output…";
            await Playback.PlayAsync(_result.Recording, _result.SampleRate);
            StatusText = _result.Summary;
        }
        catch (Exception ex)
        {
            StatusText = "Playback failed: " + ex.Message;
        }
        finally
        {
            _playing = false;
            OnPropertyChanged(nameof(PlayText));
        }
    }

    private void OnLevel(float peak)
    {
        // Map -60..0 dBFS onto the meter for a readable display.
        var db = peak <= 1e-6 ? -120 : 20 * Math.Log10(peak);
        var value = Math.Clamp((db + 60) / 60, 0, 1);
        Application.Current?.Dispatcher.BeginInvoke(() => Level = value);
    }
}
