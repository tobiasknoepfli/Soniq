using System.IO;
using System.Diagnostics;
using System.ServiceProcess;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using Soniq.Audio;
using Soniq.Common;

namespace Soniq.Troubleshooting;

/// <summary>The individual repair actions. Each returns a short outcome or throws with a readable message.</summary>
public static class Repairs
{
    public const string MicConsentKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";

    // ---------- services ----------

    public static bool AudioServicesHealthy(out List<string> problems)
    {
        problems = new List<string>();
        foreach (var (name, display) in new[] { ("AudioEndpointBuilder", "Windows Audio Endpoint Builder"), ("Audiosrv", "Windows Audio") })
        {
            try
            {
                using var sc = new ServiceController(name);
                if (sc.StartType == ServiceStartMode.Disabled) problems.Add($"'{display}' is disabled");
                else if (sc.Status != ServiceControllerStatus.Running) problems.Add($"'{display}' is {sc.Status.ToString().ToLowerInvariant()}");
            }
            catch (Exception ex)
            {
                problems.Add($"'{display}' cannot be queried ({ex.Message})");
            }
        }
        return problems.Count == 0;
    }

    public static async Task<string> RestartAudioServicesAsync()
    {
        const string script = """
              Set-Service -Name AudioEndpointBuilder -StartupType Automatic
              Set-Service -Name Audiosrv -StartupType Automatic
              Restart-Service -Name AudioEndpointBuilder -Force
              Start-Service -Name Audiosrv
              Start-Sleep -Seconds 1
            """;
        await RunAdmin(script);
        await Task.Delay(1500);
        return "Windows Audio services restarted.";
    }

    // ---------- privacy ----------

    public static string? ReadConsent(RegistryKey hive, string subKey)
    {
        try
        {
            using var key = hive.OpenSubKey(subKey);
            return key?.GetValue("Value") as string;
        }
        catch
        {
            return null;
        }
    }

    public static int? ReadPolicy()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows\AppPrivacy");
            return key?.GetValue("LetAppsAccessMicrophone") as int?;
        }
        catch
        {
            return null;
        }
    }

    public static Task<string> AllowUserMicrophoneAccessAsync()
    {
        foreach (var sub in new[] { MicConsentKey, MicConsentKey + @"\NonPackaged" })
        {
            using var key = Registry.CurrentUser.CreateSubKey(sub, true);
            key.SetValue("Value", "Allow", RegistryValueKind.String);
        }
        return Task.FromResult("Microphone access allowed for apps and desktop apps. Restart the app that needs the mic.");
    }

    public static async Task<string> AllowDeviceMicrophoneAccessAsync()
    {
        await RunAdmin($"""
              $k = 'HKLM:\{MicConsentKey}'
              if (-not (Test-Path $k)) {"{"} New-Item -Path $k -Force | Out-Null {"}"}
              Set-ItemProperty -Path $k -Name Value -Value 'Allow' -Type String
            """);
        await AllowUserMicrophoneAccessAsync();
        return "Microphone access turned on for this device.";
    }

    /// <summary>Apps that hold the microphone right now (Windows tracks this for the privacy indicator).</summary>
    public static List<string> AppsUsingMicrophone()
    {
        var apps = new List<string>();
        var self = Environment.ProcessPath ?? "";
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(MicConsentKey);
            if (root == null) return apps;
            foreach (var name in root.GetSubKeyNames().Where(n => n != "NonPackaged"))
            {
                using var app = root.OpenSubKey(name);
                if (InUse(app)) apps.Add(name.Split('_')[0]);
            }
            using var np = root.OpenSubKey("NonPackaged");
            if (np != null)
            {
                foreach (var name in np.GetSubKeyNames())
                {
                    using var app = np.OpenSubKey(name);
                    var path = name.Replace('#', '\\');
                    if (InUse(app) && !path.Equals(self, StringComparison.OrdinalIgnoreCase))
                        apps.Add(Path.GetFileName(path));
                }
            }
        }
        catch
        {
            // best effort
        }
        return apps.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool InUse(RegistryKey? key)
    {
        if (key == null) return false;
        var start = Convert.ToInt64(key.GetValue("LastUsedTimeStart") ?? 0L);
        var stop = Convert.ToInt64(key.GetValue("LastUsedTimeStop") ?? 0L);
        return start > 0 && stop == 0;
    }

    // ---------- endpoints ----------

    public static async Task<string> EnableEndpointAsync(EndpointInfo endpoint)
    {
        AudioDefaults.SetEndpointVisibility(endpoint.Id, true);
        await Task.Delay(800);
        if (EndpointCatalog.GetState(endpoint.Id) is { } s && s != DeviceState.Disabled)
            return $"Enabled '{endpoint.Name}'.";

        // Disabled in Device Manager rather than in the Sound panel: enable the device node.
        await RunAdmin($"""
              & pnputil.exe /enable-device {Elevation.Quote(endpoint.PnpInstanceId)} | Out-Null
              if ($LASTEXITCODE -notin 0, 3010) {"{"} Enable-PnpDevice -InstanceId {Elevation.Quote(endpoint.PnpInstanceId)} -Confirm:$false {"}"}
            """);
        await Task.Delay(1000);
        if (EndpointCatalog.GetState(endpoint.Id) is { } s2 && s2 != DeviceState.Disabled)
            return $"Enabled '{endpoint.Name}'.";
        throw new InvalidOperationException("Windows did not enable the device. Open Sound settings › More sound settings › Recording, right-click › Show disabled devices.");
    }

    public static async Task<string> EnableEndpointsAsync(IEnumerable<EndpointInfo> endpoints)
    {
        var done = new List<string>();
        foreach (var e in endpoints) done.Add(await EnableEndpointAsync(e));
        return string.Join(" ", done);
    }

    public static Task<string> UnmuteAsync(string endpointId) => Task.Run(() =>
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDevice(endpointId);
        var volume = device.AudioEndpointVolume;
        volume.Mute = false;
        if (volume.MasterVolumeLevelScalar < 0.3f) volume.MasterVolumeLevelScalar = 0.8f;
        return volume.Mute ? throw new InvalidOperationException("The driver refused to unmute.") : "Unmuted.";
    });

    public static float? GetLevel(string endpointId)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDevice(endpointId);
            return device.AudioEndpointVolume.MasterVolumeLevelScalar;
        }
        catch
        {
            return null;
        }
    }

    public static Task<string> SetLevelAsync(string endpointId, float level) => Task.Run(() =>
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDevice(endpointId);
        var volume = device.AudioEndpointVolume;
        volume.Mute = false;
        volume.MasterVolumeLevelScalar = level;
        return $"Microphone level set to {volume.MasterVolumeLevelScalar * 100:0}%.";
    });

    public static Task<string> MakeDefaultAsync(EndpointInfo endpoint) => Task.Run(() =>
    {
        AudioDefaults.SetDefault(endpoint.Id);
        return $"'{endpoint.Name}' is now the default microphone for all apps and calls.";
    });

    // ---------- drivers / hardware ----------

    public static async Task<string> RestartDeviceAsync(string instanceId, string displayName)
    {
        var id = Elevation.Quote(instanceId);
        await RunAdmin($"""
              & pnputil.exe /restart-device {id} | Out-Null
              if ($LASTEXITCODE -notin 0, 3010) {"{"}
                Disable-PnpDevice -InstanceId {id} -Confirm:$false
                Start-Sleep -Seconds 2
                Enable-PnpDevice -InstanceId {id} -Confirm:$false
              {"}"}
            """);
        await Task.Delay(2500);
        var status = DevNode.Query(instanceId);
        if (status.HasProblem) throw new InvalidOperationException($"'{displayName}' still {status.ProblemText}.");
        return $"'{displayName}' restarted.";
    }

    public static async Task<string> EnableDeviceAsync(string instanceId, string displayName)
    {
        await RunAdmin($"Enable-PnpDevice -InstanceId {Elevation.Quote(instanceId)} -Confirm:$false");
        await Task.Delay(2000);
        return $"'{displayName}' enabled.";
    }

    public static async Task<string> RescanHardwareAsync()
    {
        await RunAdmin("""
              & pnputil.exe /scan-devices | Out-Null
            """);
        await Task.Delay(2500);
        return "Scanned for hardware changes.";
    }

    // ---------- shortcuts ----------

    public static void OpenRecordingDevices() => Shell("control.exe", "mmsys.cpl,,1");
    public static void OpenPrivacySettings() => Shell("ms-settings:privacy-microphone");
    public static void OpenSoundSettings() => Shell("ms-settings:sound");
    public static void OpenBluetoothSettings() => Shell("ms-settings:bluetooth");

    private static void Shell(string file, string? args = null)
    {
        try
        {
            Process.Start(new ProcessStartInfo(file) { Arguments = args ?? "", UseShellExecute = true });
        }
        catch
        {
            // ignore
        }
    }

    private static async Task RunAdmin(string script)
    {
        var result = await Elevation.RunPowerShellAsync(script);
        if (result.Cancelled) throw new OperationCanceledException(result.Output);
        if (!result.Success)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(result.Output) ? "The admin task failed." : result.Output.Replace("ERROR: ", ""));
    }
}
