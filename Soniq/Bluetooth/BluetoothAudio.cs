using NAudio.CoreAudioApi;
using Soniq.Audio;
using Soniq.Audio.Interop;
using Soniq.Common;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;

namespace Soniq.Bluetooth;

/// <summary>A paired Bluetooth device that has Windows audio endpoints (headset, earbuds, speaker...).</summary>
public sealed class BluetoothAudioDevice
{
    public required string Name { get; init; }
    public required Guid ContainerId { get; init; }
    public bool IsConnected { get; init; }
    public string? Address { get; init; }
    public required List<EndpointInfo> Endpoints { get; init; }
    /// <summary>Battery level in percent, when the headset reports it to Windows.</summary>
    public int? Battery { get; init; }

    public bool HasMicrophone => Endpoints.Any(e => e.Flow == DataFlow.Capture);
    public bool MicrophoneReady => Endpoints.Any(e => e.Flow == DataFlow.Capture && e.IsActive);
    public bool AnyEndpointActive => Endpoints.Any(e => e.IsActive);

    /// <summary>The hands-free (call) profile: the headset mic plus its phone-quality output.</summary>
    public static bool IsCallProfile(EndpointInfo e) => e.Flow == DataFlow.Capture || e.IsHandsFree;
    public IEnumerable<EndpointInfo> CallEndpoints => Endpoints.Where(IsCallProfile);
    public bool HasStereo => Endpoints.Any(e => e.Flow == DataFlow.Render && !e.IsHandsFree);
    /// <summary>Music-quality mode: the call profile is switched off, so the headset stays in stereo.</summary>
    public bool MusicMode => CallEndpoints.Any() && CallEndpoints.All(e => e.State == DeviceState.Disabled);
    public bool CanToggleMusicMode => HasStereo && CallEndpoints.Any();
}

public enum RadioStatus { NoAdapter, Off, On, Unknown }

public sealed record BluetoothResult(bool Success, string Message);

public static class BluetoothAudio
{
    // KSPROPSETID_BtAudio: the property set Windows' own "Connect" button uses for Bluetooth audio.
    private static readonly Guid KsPropSetIdBtAudio = new("7FA06C40-B8F6-4C7E-8556-E8C33A12E54D");
    private const uint KsPropertyOneShotReconnect = 0;
    private const uint KsPropertyOneShotDisconnect = 1;

    private const string AepIsConnected = "System.Devices.Aep.IsConnected";
    private const string AepContainerId = "System.Devices.Aep.ContainerId";
    private const string AepAddress = "System.Devices.Aep.DeviceAddress";

    // ---------- discovery ----------

    public static async Task<List<BluetoothAudioDevice>> GetDevicesAsync()
    {
        var endpoints = await Task.Run(() => EndpointCatalog.EnumerateAll(EndpointCatalog.Visible)).ConfigureAwait(false);
        var btEndpoints = endpoints.Where(e => e.IsBluetooth && e.ContainerId != Guid.Empty).ToList();
        var paired = await GetPairedDevicesAsync().ConfigureAwait(false);

        var result = new List<BluetoothAudioDevice>();
        foreach (var group in btEndpoints.GroupBy(e => e.ContainerId))
        {
            paired.TryGetValue(group.Key, out var info);
            var list = group.OrderBy(e => e.Flow).ToList();
            bool connected = info.Name != null ? info.Connected : list.Any(e => e.IsActive);
            result.Add(new BluetoothAudioDevice
            {
                Name = info.Name ?? CleanName(list[0]),
                ContainerId = group.Key,
                IsConnected = connected,
                Address = info.Address,
                Endpoints = list,
                Battery = connected || list.Any(e => e.IsActive) ? await GetBatteryAsync(group.Key).ConfigureAwait(false) : null
            });
        }
        return result.OrderByDescending(d => d.IsConnected).ThenBy(d => d.Name).ToList();
    }

    // DEVPKEY_Bluetooth_Battery: the value Windows shows under Settings › Bluetooth & devices (hands-free headsets).
    private const string BatteryKey = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2";

    /// <summary>Battery percentage reported by the headset, or null when it does not report one.</summary>
    public static async Task<int?> GetBatteryAsync(Guid container)
    {
        try
        {
            var aqs = $"System.Devices.ContainerId:=\"{container:B}\"";
            var nodes = await DeviceInformation.FindAllAsync(aqs, new[] { BatteryKey }, DeviceInformationKind.Device);
            int? best = null;
            foreach (var node in nodes)
            {
                if (node.Properties.TryGetValue(BatteryKey, out var value) && value != null)
                {
                    int level = Convert.ToInt32(value);
                    if (level is >= 0 and <= 100) best = Math.Max(best ?? 0, level);
                }
            }
            return best;
        }
        catch
        {
            return null;
        }
    }

    // ---------- music quality (switch the hands-free profile off) ----------

    /// <summary>
    /// Switches the headset's call profile (mic + phone-quality output) off or back on. While it is off,
    /// no app can pull the headset into hands-free mode, so music stays in full stereo quality.
    /// </summary>
    public static Task<BluetoothResult> SetMusicModeAsync(Guid container, bool on) => Task.Run(() =>
    {
        var settings = AppSettings.Current;
        var prefix = container.ToString("D") + "|";
        var ids = EndpointCatalog.EnumerateAll(EndpointCatalog.Visible)
            .Where(e => e.ContainerId == container && e.IsBluetooth && BluetoothAudioDevice.IsCallProfile(e))
            .Select(e => e.Id)
            .ToList();
        if (!on)
        {
            // Also re-enable what Soniq disabled earlier, even if Windows no longer reports its details.
            foreach (var entry in settings.DisabledHandsFreeEndpoints.Where(x => x.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                if (!ids.Contains(entry[prefix.Length..])) ids.Add(entry[prefix.Length..]);
        }
        if (ids.Count == 0) return new BluetoothResult(false, "This device has no hands-free profile to switch.");

        int failures = 0, lastError = 0;
        foreach (var id in ids)
        {
            int hr = AudioDefaults.SetEndpointVisibility(id, !on);
            if (hr < 0) { failures++; lastError = hr; continue; }
            settings.DisabledHandsFreeEndpoints.RemoveAll(x => x.Equals(prefix + id, StringComparison.OrdinalIgnoreCase));
            if (on) settings.DisabledHandsFreeEndpoints.Add(prefix + id);
        }
        settings.Save();
        if (failures == ids.Count) return new BluetoothResult(false, $"Windows refused to change the hands-free profile (0x{lastError:X8}).");
        return on
            ? new BluetoothResult(true, "Music quality on: the headset stays in stereo. Its microphone is off until you switch this back.")
            : new BluetoothResult(true, "Hands-free profile back on: the headset microphone is available again.");
    });

    private static string CleanName(EndpointInfo e) => string.IsNullOrWhiteSpace(e.DeviceName) ? e.Name : e.DeviceName;

    private static async Task<Dictionary<Guid, (string? Name, bool Connected, string? Address)>> GetPairedDevicesAsync()
    {
        var map = new Dictionary<Guid, (string?, bool, string?)>();
        string[] selectors =
        {
            BluetoothDevice.GetDeviceSelectorFromPairingState(true),
            BluetoothLEDevice.GetDeviceSelectorFromPairingState(true)
        };
        foreach (var selector in selectors)
        {
            try
            {
                var devices = await DeviceInformation.FindAllAsync(selector, new[] { AepIsConnected, AepContainerId, AepAddress });
                foreach (var d in devices)
                {
                    if (d.Properties.TryGetValue(AepContainerId, out var c) && c is Guid container && !map.ContainsKey(container))
                    {
                        bool connected = d.Properties.TryGetValue(AepIsConnected, out var ic) && ic is bool b && b;
                        string? address = d.Properties.TryGetValue(AepAddress, out var a) ? a as string : null;
                        map[container] = (d.Name, connected, address);
                    }
                }
            }
            catch
            {
                // No Bluetooth stack / adapter: just return what we have.
            }
        }
        return map;
    }

    public static async Task<RadioStatus> GetRadioStatusAsync()
    {
        try
        {
            var radios = await Radio.GetRadiosAsync();
            var bt = radios.Where(r => r.Kind == RadioKind.Bluetooth).ToList();
            if (bt.Count == 0) return RadioStatus.NoAdapter;
            return bt.Any(r => r.State == RadioState.On) ? RadioStatus.On : RadioStatus.Off;
        }
        catch
        {
            return RadioStatus.Unknown;
        }
    }

    /// <summary>Turns the Bluetooth radio on/off (same as the toggle in Settings). Must be called from the UI thread.</summary>
    public static async Task<BluetoothResult> SetRadioAsync(bool on)
    {
        try
        {
            var access = await Radio.RequestAccessAsync();
            if (access != RadioAccessStatus.Allowed)
                return new(false, "Windows denied access to the Bluetooth radio (check Settings › Privacy › Radios).");
            var radios = await Radio.GetRadiosAsync();
            var bt = radios.Where(r => r.Kind == RadioKind.Bluetooth).ToList();
            if (bt.Count == 0) return new(false, "No Bluetooth adapter found.");
            foreach (var radio in bt)
            {
                var status = await radio.SetStateAsync(on ? RadioState.On : RadioState.Off);
                if (status != RadioAccessStatus.Allowed) return new(false, $"Could not switch the radio ({status}).");
            }
            return new(true, on ? "Bluetooth turned on." : "Bluetooth turned off.");
        }
        catch (Exception ex)
        {
            return new(false, ex.Message);
        }
    }

    public static async Task<BluetoothResult> RestartRadioAsync(IProgress<string>? progress = null)
    {
        progress?.Report("Turning Bluetooth off…");
        var off = await SetRadioAsync(false);
        if (!off.Success) return off;
        await Task.Delay(2500);
        progress?.Report("Turning Bluetooth on…");
        var on = await SetRadioAsync(true);
        return on.Success ? new(true, "Bluetooth radio restarted. Devices reconnect on their own within a few seconds.") : on;
    }

    // ---------- connect / disconnect / reconnect ----------

    private static List<string> FilterIds(Guid container) =>
        EndpointCatalog.EnumerateAll(DeviceState.All)
            .Where(e => e.ContainerId == container && e.IsBluetooth && e.KsFilterId != null)
            .Select(e => e.KsFilterId!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static List<EndpointInfo> ContainerEndpoints(Guid container) =>
        EndpointCatalog.EnumerateAll(EndpointCatalog.Visible).Where(e => e.ContainerId == container).ToList();

    private static int Send(IEnumerable<string> filters, uint property, out int lastError)
    {
        int ok = 0;
        lastError = 0;
        foreach (var filter in filters)
        {
            int hr = CoreAudioNative.SendKsProperty(filter, KsPropSetIdBtAudio, property);
            if (hr >= 0) ok++; else lastError = hr;
        }
        return ok;
    }

    public static Task<BluetoothResult> DisconnectAsync(Guid container, IProgress<string>? progress = null, CancellationToken cancel = default) =>
        Task.Run(async () =>
        {
            var filters = FilterIds(container);
            if (filters.Count == 0) return new BluetoothResult(false, "This device does not expose a Bluetooth audio driver that can be disconnected.");
            progress?.Report("Disconnecting…");
            if (Send(filters, KsPropertyOneShotDisconnect, out var err) == 0)
                return new BluetoothResult(false, $"The Bluetooth driver refused to disconnect (0x{err:X8}).");
            bool gone = await WaitAsync(() => !ContainerEndpoints(container).Any(e => e.IsActive), TimeSpan.FromSeconds(10), cancel);
            return gone ? new BluetoothResult(true, "Disconnected.") : new BluetoothResult(false, "Disconnect was requested but the device still reports as connected.");
        }, cancel);

    public static Task<BluetoothResult> ConnectAsync(Guid container, IProgress<string>? progress = null, CancellationToken cancel = default) =>
        Task.Run(async () =>
        {
            var filters = FilterIds(container);
            if (filters.Count == 0) return new BluetoothResult(false, "This device does not expose a Bluetooth audio driver that can be connected.");
            progress?.Report("Connecting… (make sure the device is switched on and nearby)");
            if (Send(filters, KsPropertyOneShotReconnect, out var err) == 0)
                return new BluetoothResult(false, $"The Bluetooth driver refused to connect (0x{err:X8}).");
            return await WaitForConnectionAsync(container, cancel);
        }, cancel);

    /// <summary>
    /// Disconnects and reconnects every audio profile of the device, then restores the default devices
    /// that pointed at it (Windows often moves defaults elsewhere during a reconnect).
    /// </summary>
    public static Task<BluetoothResult> ReconnectAsync(Guid container, IProgress<string>? progress = null, CancellationToken cancel = default) =>
        Task.Run(async () =>
        {
            var filters = FilterIds(container);
            if (filters.Count == 0)
                return new BluetoothResult(false, "This device does not expose a Bluetooth audio driver that can be reconnected. Try 'Hard reset'.");

            var before = ContainerEndpoints(container);
            var savedDefaults = SaveDefaults(before);

            if (before.Any(e => e.IsActive))
            {
                progress?.Report("Disconnecting…");
                if (Send(filters, KsPropertyOneShotDisconnect, out var err) == 0)
                    return new BluetoothResult(false, $"The Bluetooth driver refused to disconnect (0x{err:X8}). Try 'Hard reset'.");
                await WaitAsync(() => !ContainerEndpoints(container).Any(e => e.IsActive), TimeSpan.FromSeconds(10), cancel);
                await Task.Delay(1500, cancel); // let the headset finish tearing down its links
            }

            progress?.Report("Reconnecting…");
            if (Send(filters, KsPropertyOneShotReconnect, out var err2) == 0)
                return new BluetoothResult(false, $"The Bluetooth driver refused to reconnect (0x{err2:X8}). Try 'Hard reset'.");

            var result = await WaitForConnectionAsync(container, cancel);
            if (result.Success)
            {
                var restored = RestoreDefaults(savedDefaults);
                if (restored > 0) result = result with { Message = result.Message + " Default device restored." };
            }
            return result;
        }, cancel);

    private static async Task<BluetoothResult> WaitForConnectionAsync(Guid container, CancellationToken cancel)
    {
        bool any = await WaitAsync(() => ContainerEndpoints(container).Any(e => e.IsActive), TimeSpan.FromSeconds(20), cancel);
        if (!any)
            return new BluetoothResult(false, "The device did not come back within 20 s. Is it switched on, in range, and not connected to another phone/PC?");

        // The hands-free (mic) profile often attaches a few seconds after stereo audio.
        if (ContainerEndpoints(container).Any(e => e.Flow == DataFlow.Capture))
            await WaitAsync(() => ContainerEndpoints(container).Any(e => e.Flow == DataFlow.Capture && e.IsActive), TimeSpan.FromSeconds(6), cancel);

        var now = ContainerEndpoints(container);
        var micDown = now.Any(e => e.Flow == DataFlow.Capture) && !now.Any(e => e.Flow == DataFlow.Capture && e.IsActive);
        return micDown
            ? new BluetoothResult(true, "Reconnected, but the microphone (hands-free) profile did not come back.")
            : new BluetoothResult(true, "Reconnected.");
    }

    private static async Task<bool> WaitAsync(Func<bool> condition, TimeSpan timeout, CancellationToken cancel)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            cancel.ThrowIfCancellationRequested();
            if (condition()) return true;
            await Task.Delay(400, cancel);
        }
        return condition();
    }

    private static List<(string Id, Role Role)> SaveDefaults(List<EndpointInfo> endpoints)
    {
        var saved = new List<(string, Role)>();
        foreach (var flow in new[] { DataFlow.Render, DataFlow.Capture })
        foreach (var role in new[] { Role.Console, Role.Multimedia, Role.Communications })
        {
            var id = AudioDefaults.TryGetDefaultId(flow, role);
            if (id != null && endpoints.Any(e => e.Id == id)) saved.Add((id, role));
        }
        return saved;
    }

    private static int RestoreDefaults(List<(string Id, Role Role)> saved)
    {
        int restored = 0;
        foreach (var (id, role) in saved)
        {
            var flow = EndpointCatalog.Find(id, DataFlow.Render) != null ? DataFlow.Render : DataFlow.Capture;
            if (AudioDefaults.TryGetDefaultId(flow, role) == id) continue;
            try
            {
                AudioDefaults.SetDefault(id, role);
                restored++;
            }
            catch
            {
                // endpoint not active yet; ignore
            }
        }
        return restored;
    }

    /// <summary>
    /// Fallback when the driver-level reconnect is not supported: disables and re-enables the device's
    /// Bluetooth driver nodes (needs admin, one UAC prompt). This forces a full reconnection.
    /// </summary>
    public static async Task<BluetoothResult> HardResetAsync(Guid container, IProgress<string>? progress = null)
    {
        progress?.Report("Resetting Bluetooth drivers (admin)…");
        var id = Elevation.Quote(container.ToString("B"));
        var script = $$"""
              $c = {{id}}
              $devs = @(Get-PnpDevice -PresentOnly | Where-Object { $_.InstanceId -match '^(BTHENUM|BTHHFENUM|BTHLE|BTHLEDEVICE)\\' } | Where-Object {
                try { (Get-PnpDeviceProperty -InstanceId $_.InstanceId -KeyName 'DEVPKEY_Device_ContainerId' -ErrorAction Stop).Data -eq $c } catch { $false }
              })
              if ($devs.Count -eq 0) { throw 'No Bluetooth driver nodes found for this device.' }
              $active = @($devs | Where-Object { $_.Status -eq 'OK' })
              foreach ($d in $active) { Disable-PnpDevice -InstanceId $d.InstanceId -Confirm:$false -ErrorAction SilentlyContinue }
              Start-Sleep -Seconds 3
              foreach ($d in $devs) { Enable-PnpDevice -InstanceId $d.InstanceId -Confirm:$false -ErrorAction SilentlyContinue }
            """;
        var result = await Elevation.RunPowerShellAsync(script);
        if (result.Cancelled) return new(false, result.Output);
        if (!result.Success) return new(false, "Hard reset failed: " + result.Output.Replace("ERROR: ", ""));
        progress?.Report("Waiting for the device…");
        var wait = await Task.Run(() => WaitForConnectionAsync(container, CancellationToken.None));
        return wait.Success ? new(true, "Hard reset done. " + wait.Message) : new(false, "Drivers were reset. " + wait.Message);
    }
}
