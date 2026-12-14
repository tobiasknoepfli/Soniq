using Soniq.Common;

namespace Soniq.Bluetooth;

/// <summary>
/// Reconnects Bluetooth headsets whose connection dropped by itself (out of range for a moment, driver hiccup,
/// the PC woke from sleep). Devices the user disconnected in Soniq, or that are being worked on, are left alone,
/// and nothing happens while Bluetooth is off.
/// </summary>
public static class BluetoothGuard
{
    private static readonly TimeSpan[] Attempts = { TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(40) };
    private static readonly Dictionary<Guid, bool> LastConnected = new();
    private static readonly Dictionary<Guid, DateTime> QuietUntil = new();
    private static readonly HashSet<Guid> Reconnecting = new();
    private static readonly object Lock = new();
    private static bool _checking;
    private static bool _pending;

    /// <summary>Reports progress ("Reconnecting …", "… is back") for the status bar.</summary>
    public static event Action<string, bool>? Status;

    /// <summary>Call before a deliberate action (disconnect, reconnect, hard reset) so the guard does not fight it.</summary>
    public static void Suppress(Guid container, TimeSpan duration)
    {
        lock (Lock) QuietUntil[container] = DateTime.UtcNow + duration;
    }

    /// <summary>The user disconnected the device on purpose: forget it until it connects again.</summary>
    public static void UserDisconnected(Guid container)
    {
        lock (Lock)
        {
            LastConnected[container] = false;
            QuietUntil[container] = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        }
    }

    /// <summary>Called on every audio device change.</summary>
    public static async void OnDevicesChanged()
    {
        if (_checking)
        {
            _pending = true;
            return;
        }
        _checking = true;
        try
        {
            do
            {
                _pending = false;
                await CheckAsync();
            } while (_pending);
        }
        catch
        {
            // Never let the background guard disturb the app.
        }
        finally
        {
            _checking = false;
        }
    }

    private static async Task CheckAsync()
    {
        var devices = await BluetoothAudio.GetDevicesAsync();
        var dropped = new List<BluetoothAudioDevice>();
        lock (Lock)
        {
            foreach (var d in devices)
            {
                bool now = d.AnyEndpointActive;
                bool quiet = QuietUntil.TryGetValue(d.ContainerId, out var until) && DateTime.UtcNow < until;
                if (LastConnected.TryGetValue(d.ContainerId, out var before) && before && !now && !quiet && !Reconnecting.Contains(d.ContainerId))
                    dropped.Add(d);
                LastConnected[d.ContainerId] = now;
            }
        }
        if (dropped.Count == 0 || !AppSettings.Current.BluetoothAutoReconnect) return;
        // Bluetooth switched off (or flight mode): every device drops on purpose.
        if (await BluetoothAudio.GetRadioStatusAsync() != RadioStatus.On) return;
        foreach (var d in dropped) _ = ReconnectLoopAsync(d);
    }

    private static async Task ReconnectLoopAsync(BluetoothAudioDevice device)
    {
        lock (Lock) Reconnecting.Add(device.ContainerId);
        try
        {
            for (int i = 0; i < Attempts.Length; i++)
            {
                await Task.Delay(Attempts[i]);
                if (!AppSettings.Current.BluetoothAutoReconnect) return;
                lock (Lock)
                {
                    if (QuietUntil.TryGetValue(device.ContainerId, out var until) && DateTime.UtcNow < until) return;
                }
                var current = (await BluetoothAudio.GetDevicesAsync()).FirstOrDefault(d => d.ContainerId == device.ContainerId);
                if (current == null) return;          // unpaired meanwhile
                if (current.AnyEndpointActive) return; // came back by itself

                Status?.Invoke($"{device.Name} dropped: reconnecting (attempt {i + 1}/{Attempts.Length})…", false);
                var result = await BluetoothAudio.ConnectAsync(device.ContainerId);
                if (result.Success)
                {
                    lock (Lock) LastConnected[device.ContainerId] = true;
                    Status?.Invoke($"{device.Name} reconnected automatically.", false);
                    return;
                }
            }
            Status?.Invoke($"{device.Name} could not be reconnected. It is probably switched off or out of range.", true);
        }
        finally
        {
            lock (Lock) Reconnecting.Remove(device.ContainerId);
        }
    }
}
