using NAudio.CoreAudioApi;
using Soniq.Audio;
using Soniq.Common;

namespace Soniq.Troubleshooting;

/// <summary>
/// "Am I ready for this call?" in one go: the call output really plays, the call microphone works end to end
/// (the full troubleshooter including a speech test), and the microphone can hear the speakers.
/// </summary>
public static class CallCheck
{
    // EndpointFormFactor values that do not put sound into the room.
    private static readonly int[] WornOnHead = { 3, 5, 6 }; // headphones, headset, handset

    public static EndpointInfo? DefaultOutput(IEnumerable<EndpointInfo> outputs) => PickDefault(outputs);
    public static EndpointInfo? DefaultMicrophone(IEnumerable<EndpointInfo> mics) => PickDefault(mics);

    private static EndpointInfo? PickDefault(IEnumerable<EndpointInfo> list)
    {
        var active = list.Where(e => e.IsActive).ToList();
        return active.FirstOrDefault(e => e.IsDefaultCommunications) ?? active.FirstOrDefault(e => e.IsDefault) ?? active.FirstOrDefault();
    }

    public static async Task<List<CheckResult>> RunAsync(EndpointInfo? output, EndpointInfo? mic,
        IProgress<CheckResult> report, IProgress<string> phase, CancellationToken cancel)
    {
        var results = new List<CheckResult>();
        void Add(CheckResult r)
        {
            results.Add(r);
            report.Report(r);
        }

        // 1. Speakers / headset output
        phase.Report("🔊 Checking the speaker or headset (a short beep)…");
        foreach (var r in await CheckOutputAsync(output, cancel)) Add(r);
        bool outputWorks = !results.Any(r => r.Status == Severity.Fail);

        // 2. Microphone: the full troubleshooter, passes folded into one line.
        if (mic == null)
        {
            Add(new CheckResult("Microphone", Severity.Fail, "No working microphone. Open the Troubleshoot tab to find out why."));
        }
        else
        {
            int passed = 0;
            var micResults = new List<CheckResult>();
            var collector = new UiProgress<CheckResult>(r =>
            {
                if (r.Status == Severity.Pass) passed++;
                else { micResults.Add(r); Add(r); }
            });
            await Troubleshooter.RunAsync(mic.Id, collector, phase, cancel);
            Add(new CheckResult($"Microphone: {mic.Name}", passed > 0 && !micResults.Any(r => r.Status >= Severity.Warning) ? Severity.Pass : Severity.Info,
                $"{passed} checks passed (services, privacy, driver, mute, level, signal…)."));
            if (!mic.IsDefaultCommunications)
                Add(new CheckResult("Call microphone", Severity.Info,
                    $"Calls use another microphone by default. Make '{mic.Name}' the one Teams, Zoom & co. pick?",
                    new Fix("Use for calls", () => Task.Run(() =>
                    {
                        AudioDefaults.SetDefault(mic.Id, Role.Communications);
                        return $"'{mic.Name}' is now the default microphone for calls.";
                    }))));

            // 3. Can the microphone hear the speakers?
            bool micWorks = !micResults.Any(r => r.Status == Severity.Fail);
            if (output is { IsActive: true } && outputWorks && micWorks)
            {
                cancel.ThrowIfCancellationRequested();
                phase.Report("🎙 Playing three tones and listening with the microphone… keep quiet for 3 seconds.");
                var hear = await OutputTester.HearingCheckAsync(output.Id, mic.Id, cancel: cancel);
                Add(Hearing(hear, output, mic));
            }
        }

        phase.Report("Done.");
        return results;
    }

    private static async Task<List<CheckResult>> CheckOutputAsync(EndpointInfo? output, CancellationToken cancel)
    {
        var list = new List<CheckResult>();
        if (output == null)
        {
            list.Add(new CheckResult("Speaker / headset", Severity.Fail, "No working speakers or headphones. Plug them in or connect your headset (Bluetooth tab)."));
            return list;
        }
        if (!output.IsActive)
        {
            list.Add(new CheckResult($"Speaker: {output.Name}", Severity.Fail, $"{output.StateText}. Connect it or pick another output."));
            return list;
        }

        var info = await Task.Run(() => OutputTester.Inspect(output.Id), cancel);
        if (info?.Muted == true)
            list.Add(new CheckResult("Speaker muted", Severity.Fail, "The output is muted: you will not hear the other side.",
                new Fix("Unmute", () => Repairs.UnmuteAsync(output.Id))));
        else if (info != null && info.Volume < 0.1f)
            list.Add(new CheckResult("Speaker volume", Severity.Warning, $"Volume is at {info.Volume * 100:0}%: the other side will be hard to hear.",
                new Fix("Volume to 60%", () => SetVolumeAsync(output.Id, 0.6f))));

        var quick = await OutputTester.QuickCheckAsync(output.Id, cancel: cancel);
        if (quick.Verdict == Severity.Fail)
        {
            var fix = string.IsNullOrEmpty(output.DriverInstanceId)
                ? null
                : new Fix("Restart driver", () => Repairs.RestartDeviceAsync(output.DriverInstanceId!, output.DeviceName), needsAdmin: true);
            list.Add(new CheckResult($"Speaker: {output.Name}", Severity.Fail, quick.Summary, fix));
        }
        else
        {
            list.Add(new CheckResult($"Speaker: {output.Name}", Severity.Pass, "Plays sound" + (info != null ? $" (volume {info.Volume * 100:0}%)." : ".")));
        }

        if (!output.IsDefaultCommunications)
            list.Add(new CheckResult("Call output", Severity.Info,
                $"Calls play on another device by default. Make '{output.Name}' the one Teams, Zoom & co. use?",
                new Fix("Use for calls", () => Task.Run(() =>
                {
                    AudioDefaults.SetDefault(output.Id, Role.Communications);
                    return $"'{output.Name}' is now the default output for calls.";
                }))));
        return list;
    }

    private static CheckResult Hearing(OutputTestResult hear, EndpointInfo output, EndpointInfo mic)
    {
        bool worn = WornOnHead.Contains(output.FormFactor) || output.IsBluetooth;
        bool sameHeadset = output.ContainerId != Guid.Empty && output.ContainerId == mic.ContainerId;
        if (!hear.Started)
            return new CheckResult("Speaker → microphone", Severity.Info, "Could not run the hearing check: " + hear.Summary);
        if (hear.TonesHeard >= 2)
        {
            return worn || sameHeadset
                ? new CheckResult("Speaker → microphone", Severity.Pass, "Sound comes out and the microphone works.")
                : new CheckResult("Speaker → microphone", Severity.Info,
                    "Sound really comes out, and the microphone picks up your speakers. Call apps cancel the echo, but a headset gives the other side the clearest sound.");
        }
        return worn
            ? new CheckResult("Speaker → microphone", Severity.Pass, "The microphone did not hear the headphones, as it should be: no echo for the other side.")
            : new CheckResult("Speaker → microphone", Severity.Warning,
                "The microphone did not hear the speakers. Check that they are switched on and turned up, or that you are not wearing headphones on another output.");
    }

    private static Task<string> SetVolumeAsync(string id, float level) => Task.Run(() =>
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDevice(id);
        device.AudioEndpointVolume.Mute = false;
        device.AudioEndpointVolume.MasterVolumeLevelScalar = level;
        return $"Volume set to {level * 100:0}%.";
    });
}
