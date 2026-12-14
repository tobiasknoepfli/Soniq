using Microsoft.Win32;
using NAudio.CoreAudioApi;
using Soniq.Audio;
using Soniq.Bluetooth;

namespace Soniq.Troubleshooting;

/// <summary>
/// Walks the whole chain a microphone signal travels through (services → policy → privacy → device →
/// driver → Bluetooth profile → mute/level → default routing → live signal), reports each link and offers
/// a concrete repair wherever one exists.
/// </summary>
public static class Troubleshooter
{
    public static async Task<List<CheckResult>> RunAsync(string? targetId, IProgress<CheckResult> report, IProgress<string> phase, CancellationToken cancel)
    {
        var results = new List<CheckResult>();
        void Add(CheckResult r)
        {
            results.Add(r);
            report.Report(r);
        }

        phase.Report("Checking Windows audio services…");
        Add(await Task.Run(CheckServices, cancel));

        phase.Report("Checking privacy settings…");
        foreach (var r in await Task.Run(CheckPrivacy, cancel)) Add(r);

        phase.Report("Looking for microphones…");
        var captures = await Task.Run(() => EndpointCatalog.Enumerate(DataFlow.Capture, DeviceState.All), cancel);
        foreach (var r in CheckInventory(captures)) Add(r);

        var target = captures.FirstOrDefault(e => e.Id == targetId)
                     ?? captures.FirstOrDefault(e => e.IsDefault && e.IsActive);

        phase.Report("Checking Bluetooth headsets…");
        foreach (var r in await CheckBluetoothAsync(target)) Add(r);

        if (target == null)
        {
            Add(new CheckResult("Microphone to test", Severity.Info, "No microphone selected and no default microphone available, so the device checks were skipped."));
            phase.Report("Done.");
            return results;
        }

        cancel.ThrowIfCancellationRequested();
        phase.Report($"Checking '{target.Name}'…");
        foreach (var r in await Task.Run(() => CheckTarget(target), cancel)) Add(r);

        var busy = Repairs.AppsUsingMicrophone();
        if (busy.Count > 0)
            Add(new CheckResult("Apps using a microphone", Severity.Info,
                $"Currently using a microphone: {string.Join(", ", busy)}. An app can block others if it takes exclusive control."));

        if (target.IsActive)
        {
            cancel.ThrowIfCancellationRequested();
            phase.Report("🎙 Listening for 4 seconds: say something now…");
            var test = await MicTester.RunAsync(target.Id, TimeSpan.FromSeconds(4), TestMode.Speech, keepRecording: false, cancel: cancel);
            Add(SignalCheck(target, test, busy));
        }

        phase.Report("Done.");
        return results;
    }

    // ---------- 1. services ----------

    private static CheckResult CheckServices()
    {
        if (Repairs.AudioServicesHealthy(out var problems))
            return new CheckResult("Windows Audio services", Severity.Pass, "Windows Audio and Audio Endpoint Builder are running.");
        return new CheckResult("Windows Audio services", Severity.Fail,
            string.Join("; ", problems) + ". Without these services no app can record or play audio.",
            new Fix("Start audio services", Repairs.RestartAudioServicesAsync, needsAdmin: true));
    }

    // ---------- 2. policy & privacy ----------

    private static List<CheckResult> CheckPrivacy()
    {
        var list = new List<CheckResult>();
        if (Repairs.ReadPolicy() == 2)
        {
            list.Add(new CheckResult("Organization policy", Severity.Fail,
                "A Group Policy (LetAppsAccessMicrophone = Force Deny) blocks microphone access. Only your IT administrator can change this."));
        }

        var device = Repairs.ReadConsent(Registry.LocalMachine, Repairs.MicConsentKey);
        var apps = Repairs.ReadConsent(Registry.CurrentUser, Repairs.MicConsentKey);
        var desktop = Repairs.ReadConsent(Registry.CurrentUser, Repairs.MicConsentKey + @"\NonPackaged");

        if (IsDeny(device))
        {
            list.Add(new CheckResult("Privacy: microphone access", Severity.Fail,
                "Microphone access is turned off for this whole device (Settings › Privacy › Microphone). Every app receives silence.",
                new Fix("Turn on", Repairs.AllowDeviceMicrophoneAccessAsync, needsAdmin: true)));
        }
        if (IsDeny(apps))
        {
            list.Add(new CheckResult("Privacy: apps", Severity.Fail,
                "'Let apps access your microphone' is off. Apps receive silence or an error.",
                new Fix("Allow apps", Repairs.AllowUserMicrophoneAccessAsync)));
        }
        else if (IsDeny(desktop))
        {
            list.Add(new CheckResult("Privacy: desktop apps", Severity.Fail,
                "'Let desktop apps access your microphone' is off. Teams, Zoom, Discord, OBS and browsers receive silence.",
                new Fix("Allow desktop apps", Repairs.AllowUserMicrophoneAccessAsync)));
        }

        if (list.Count == 0)
            list.Add(new CheckResult("Privacy settings", Severity.Pass, "Windows allows apps and desktop apps to use the microphone."));
        return list;
    }

    private static bool IsDeny(string? value) => string.Equals(value, "Deny", StringComparison.OrdinalIgnoreCase);

    // ---------- 3. inventory ----------

    private static List<CheckResult> CheckInventory(List<EndpointInfo> captures)
    {
        var list = new List<CheckResult>();
        var active = captures.Where(e => e.IsActive).ToList();
        var disabled = captures.Where(e => e.State == DeviceState.Disabled).ToList();
        var unplugged = captures.Where(e => e.State == DeviceState.Unplugged).ToList();

        if (active.Count == 0)
        {
            var parts = new List<string>();
            if (disabled.Count > 0) parts.Add($"{disabled.Count} disabled ({Names(disabled)})");
            if (unplugged.Count > 0) parts.Add($"{unplugged.Count} unplugged/disconnected ({Names(unplugged)})");
            var detail = parts.Count > 0
                ? "No microphone is ready. Found " + string.Join(", ", parts) + "."
                : "Windows does not see any microphone. Check the cable/USB port, or that the headset is paired and switched on.";
            Fix? fix = disabled.Count > 0
                ? new Fix(disabled.Count == 1 ? "Enable it" : "Enable all", () => Repairs.EnableEndpointsAsync(disabled))
                : new Fix("Scan for hardware", Repairs.RescanHardwareAsync, needsAdmin: true);
            list.Add(new CheckResult("Microphones", Severity.Fail, detail, fix));
        }
        else
        {
            list.Add(new CheckResult("Microphones", Severity.Pass, $"{active.Count} ready: {Names(active)}."));
            if (disabled.Count > 0)
            {
                list.Add(new CheckResult("Disabled microphones", Severity.Info,
                    $"Disabled in Windows: {Names(disabled)}. Disabled devices are invisible to every app.",
                    new Fix(disabled.Count == 1 ? "Enable it" : "Enable all", () => Repairs.EnableEndpointsAsync(disabled))));
            }
        }
        return list;
    }

    private static string Names(IEnumerable<EndpointInfo> e) => string.Join(", ", e.Select(x => x.Name));

    // ---------- 4. Bluetooth ----------

    private static async Task<List<CheckResult>> CheckBluetoothAsync(EndpointInfo? target)
    {
        var list = new List<CheckResult>();
        List<BluetoothAudioDevice> devices;
        try
        {
            devices = await BluetoothAudio.GetDevicesAsync();
        }
        catch
        {
            return list;
        }
        if (devices.Count == 0) return list;

        var radio = await BluetoothAudio.GetRadioStatusAsync();
        if (radio == RadioStatus.Off)
        {
            list.Add(new CheckResult("Bluetooth", Severity.Warning,
                "Bluetooth is turned off, so your Bluetooth headsets cannot connect.",
                new Fix("Turn Bluetooth on", async () => (await BluetoothAudio.SetRadioAsync(true)) is { Success: true } r ? r.Message : throw new InvalidOperationException("Could not turn Bluetooth on."))));
            return list;
        }

        foreach (var d in devices.Where(d => d.HasMicrophone))
        {
            var mics = d.Endpoints.Where(e => e.Flow == DataFlow.Capture).ToList();
            var disabled = mics.Where(e => e.State == DeviceState.Disabled).ToList();
            bool stereoUp = d.Endpoints.Any(e => e.Flow == DataFlow.Render && e.IsActive);
            if (disabled.Count > 0)
            {
                list.Add(new CheckResult($"Bluetooth: {d.Name}", Severity.Fail,
                    "The headset's microphone (Hands-Free) endpoint is disabled in Windows, so only music playback works.",
                    new Fix("Enable mic", () => Repairs.EnableEndpointsAsync(disabled))));
            }
            else if (stereoUp && !d.MicrophoneReady)
            {
                list.Add(new CheckResult($"Bluetooth: {d.Name}", Severity.Warning,
                    "Connected for music (stereo) but its microphone profile is not connected. A reconnect usually brings it back.",
                    new Fix("Reconnect", () => BtFix(BluetoothAudio.ReconnectAsync(d.ContainerId)))));
            }
            else if (target != null && target.ContainerId == d.ContainerId && !d.AnyEndpointActive)
            {
                list.Add(new CheckResult($"Bluetooth: {d.Name}", Severity.Fail,
                    "This headset is paired but not connected.",
                    new Fix("Connect", () => BtFix(BluetoothAudio.ConnectAsync(d.ContainerId)))));
            }
        }

        if (target is { IsBluetooth: true, IsActive: true })
        {
            list.Add(new CheckResult("Bluetooth audio quality", Severity.Info,
                "Bluetooth headset mics use the Hands-Free profile: while any app records, sound drops to phone quality and the stereo output pauses. That is a Bluetooth limitation, not a fault. For good quality, use a USB/wired mic and keep the headset for listening."));
        }
        return list;
    }

    private static async Task<string> BtFix(Task<BluetoothResult> task)
    {
        var result = await task;
        return result.Success ? result.Message : throw new InvalidOperationException(result.Message);
    }

    // ---------- 5. selected device ----------

    private static List<CheckResult> CheckTarget(EndpointInfo t)
    {
        var list = new List<CheckResult>();
        string title = "Device state";
        switch (t.State)
        {
            case DeviceState.Disabled:
                list.Add(new CheckResult(title, Severity.Fail, $"'{t.Name}' is disabled in Windows.",
                    new Fix("Enable", () => Repairs.EnableEndpointAsync(t))));
                return list;
            case DeviceState.Unplugged when t.IsBluetooth:
                list.Add(new CheckResult(title, Severity.Fail, $"'{t.Name}' is a Bluetooth device that is not connected.",
                    new Fix("Connect", () => BtFix(BluetoothAudio.ConnectAsync(t.ContainerId)))));
                return list;
            case DeviceState.Unplugged:
                list.Add(new CheckResult(title, Severity.Fail,
                    $"'{t.Name}' is unplugged: Windows does not detect anything in that jack/port. Re-seat the plug, try the other jack (pink = mic), or check that the front-panel connector is wired to the motherboard."));
                return list;
            case DeviceState.NotPresent:
                list.Add(new CheckResult(title, Severity.Fail, $"The hardware for '{t.Name}' is not present.",
                    new Fix("Scan for hardware", Repairs.RescanHardwareAsync, needsAdmin: true)));
                return list;
        }
        list.Add(new CheckResult(title, Severity.Pass, $"'{t.Name}' is enabled and connected."));

        // Driver
        if (!string.IsNullOrEmpty(t.DriverInstanceId))
        {
            var node = DevNode.Query(t.DriverInstanceId);
            var name = node.Name ?? t.DeviceName;
            if (node.HasProblem)
            {
                var fix = node.ProblemCode == 22
                    ? new Fix("Enable device", () => Repairs.EnableDeviceAsync(node.InstanceId, name), needsAdmin: true)
                    : node.ProblemCode == 28
                        ? null
                        : new Fix("Restart driver", () => Repairs.RestartDeviceAsync(node.InstanceId, name), needsAdmin: true);
                var hint = node.ProblemCode == 28 ? " Install the driver from the manufacturer or via Windows Update." : "";
                list.Add(new CheckResult("Driver", Severity.Fail, $"'{name}' {node.ProblemText}.{hint}", fix));
            }
            else if (node.Exists && node.Present)
            {
                list.Add(new CheckResult("Driver", Severity.Pass, $"'{name}' is working properly."));
            }
        }

        // Mute & level
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDevice(t.Id);
            var volume = device.AudioEndpointVolume;
            var level = volume.MasterVolumeLevelScalar;
            if (volume.Mute)
                list.Add(new CheckResult("Mute", Severity.Fail, "The microphone is muted in Windows.", new Fix("Unmute", () => Repairs.UnmuteAsync(t.Id))));
            else if (level < 0.05f)
                list.Add(new CheckResult("Level", Severity.Fail, $"The microphone level is {level * 100:0}%: effectively off.", new Fix("Set to 80%", () => Repairs.SetLevelAsync(t.Id, 0.8f))));
            else if (level < 0.3f)
                list.Add(new CheckResult("Level", Severity.Warning, $"The microphone level is low ({level * 100:0}%). Others may hear you very quietly.", new Fix("Set to 80%", () => Repairs.SetLevelAsync(t.Id, 0.8f))));
            else
                list.Add(new CheckResult("Mute & level", Severity.Pass, $"Not muted, level {level * 100:0}%."));
        }
        catch (Exception ex)
        {
            list.Add(new CheckResult("Mute & level", Severity.Warning, "Could not read the volume control: " + ex.Message));
        }

        // Default routing
        if (!t.IsDefault)
        {
            var current = EndpointCatalog.Enumerate(DataFlow.Capture, DeviceState.Active).FirstOrDefault(e => e.IsDefault);
            list.Add(new CheckResult("Default microphone", Severity.Warning,
                $"Apps that use 'Default' record from {(current != null ? $"'{current.Name}'" : "nothing")}, not from this microphone.",
                new Fix("Make default", () => Repairs.MakeDefaultAsync(t))));
        }
        else if (!t.IsDefaultCommunications)
        {
            var comms = EndpointCatalog.Enumerate(DataFlow.Capture, DeviceState.Active).FirstOrDefault(e => e.IsDefaultCommunications);
            list.Add(new CheckResult("Default for calls", Severity.Warning,
                $"This is the default microphone, but call apps (Teams, Zoom, Discord) use {(comms != null ? $"'{comms.Name}'" : "another device")}.",
                new Fix("Use for calls too", () => Repairs.MakeDefaultAsync(t))));
        }
        else
        {
            list.Add(new CheckResult("Default microphone", Severity.Pass, "This is the default microphone for apps and calls."));
        }
        return list;
    }

    // ---------- 6. live signal ----------

    private static CheckResult SignalCheck(EndpointInfo t, MicTestResult r, List<string> busy)
    {
        const string title = "Live signal test";
        Fix? restartDriver = string.IsNullOrEmpty(t.DriverInstanceId)
            ? null
            : new Fix("Restart driver", () => Repairs.RestartDeviceAsync(t.DriverInstanceId!, t.DeviceName), needsAdmin: true);

        if (!r.Started)
        {
            uint code = unchecked((uint)r.ErrorCode);
            if (code == 0x8889000A)
                return new CheckResult(title, Severity.Fail, r.Error + (busy.Count > 0 ? $" In use by: {string.Join(", ", busy)}." : ""));
            if (code == 0x80070005)
                return new CheckResult(title, Severity.Fail, r.Error!, new Fix("Allow access", Repairs.AllowUserMicrophoneAccessAsync));
            return new CheckResult(title, Severity.Fail, "Recording failed: " + r.Error, restartDriver);
        }

        if (r.DigitalSilence)
        {
            return new CheckResult(title, Severity.Fail,
                "Windows receives pure digital silence although the settings above look fine. Most likely: a hardware mute (headset mute button, inline cable switch, a laptop key with a mic LED, or a privacy shutter). If none applies, the driver is stuck: restart it.",
                restartDriver);
        }
        // Only offer level changes that actually change something.
        var level = Repairs.GetLevel(t.Id);
        Fix? raise = level is < 0.95f ? new Fix("Set level to 100%", () => Repairs.SetLevelAsync(t.Id, 1.0f)) : null;
        Fix? lower = level is > 0.75f ? new Fix("Lower level to 70%", () => Repairs.SetLevelAsync(t.Id, 0.7f)) : null;

        if (r.PeakDb < -65 || r.SpeechDb < -70)
        {
            var levelHint = raise != null ? " Raising the level may help." : " The level is already at maximum, so the signal is lost before Windows: check the hardware.";
            return new CheckResult(title, Severity.Fail,
                $"Almost no signal (voice {r.SpeechDb:0} dB, peak {r.PeakDb:0} dB). Check the mute switch/button and that the plug is in the mic jack.{levelHint}",
                raise ?? restartDriver);
        }
        if (r.ClipPercent > 0.1)
        {
            return new CheckResult(title, Severity.Warning,
                $"Your voice clips ({r.ClipPercent:0.##}% of samples at maximum) and will sound distorted." +
                (lower == null ? " The Windows level is already low: turn down the gain on the device itself or disable mic boost." : ""),
                lower);
        }
        if (r.SpeechDb < -50)
        {
            return new CheckResult(title, Severity.Warning,
                $"Signal works but your voice is very quiet ({r.SpeechDb:0} dB)." +
                (raise == null ? " The level is already at maximum: move closer, or enable 'Microphone Boost' in the device's Levels tab (Sound panel)." : ""),
                raise);
        }
        var worst = r.Findings.Where(f => f.Severity >= Severity.Warning).ToList();
        if (worst.Count > 0)
            return new CheckResult(title, Severity.Warning, string.Join(" ", worst.Select(f => f.Text)) + $" ({r.MetricsText})");

        return new CheckResult(title, Severity.Pass,
            $"The microphone delivers a clean signal. Voice {r.SpeechDb:0} dB, noise floor {r.NoiseDb:0} dB, {r.FormatText}.");
    }

    public static string BuildReport(EndpointInfo? target, IEnumerable<CheckResult> results)
    {
        var lines = new List<string>
        {
            $"Soniq microphone troubleshooter, {DateTime.Now:yyyy-MM-dd HH:mm}",
            $"Windows {Environment.OSVersion.Version}",
            target != null ? $"Device: {target.Name} [{target.StateText}] {target.DriverInstanceId}" : "Device: (none)",
            ""
        };
        lines.AddRange(results.Select(r => r.ReportLine));
        return string.Join(Environment.NewLine, lines);
    }
}
