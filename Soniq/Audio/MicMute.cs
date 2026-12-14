using NAudio.CoreAudioApi;

namespace Soniq.Audio;

/// <summary>
/// Mutes every microphone at the Windows level, so no app (Teams, Zoom, Discord, the browser…) can hear you.
/// Remembers which mics were already muted, so unmuting does not switch on a mic you had muted on purpose.
/// </summary>
public static class MicMute
{
    private static readonly HashSet<string> MutedByUs = new();
    private static readonly object Lock = new();

    /// <summary>True when Soniq's mute is engaged.</summary>
    public static bool IsMuted { get; private set; }

    public static event EventHandler? StateChanged;

    public static bool Toggle()
    {
        SetMuted(!IsMuted);
        return IsMuted;
    }

    public static void SetMuted(bool mute)
    {
        lock (Lock)
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                using (device)
                {
                    try
                    {
                        var volume = device.AudioEndpointVolume;
                        if (mute && !volume.Mute)
                        {
                            volume.Mute = true;
                            MutedByUs.Add(device.ID);
                        }
                        else if (!mute && MutedByUs.Contains(device.ID))
                        {
                            volume.Mute = false;
                        }
                    }
                    catch
                    {
                        // A mic without volume control cannot be muted here; the others still are.
                    }
                }
            }
            if (!mute) MutedByUs.Clear();
            IsMuted = mute;
        }
        StateChanged?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>
    /// Keeps the state honest: mutes mics plugged in while muted, and notices when the user (or an app)
    /// unmuted the microphone somewhere else.
    /// </summary>
    public static void Sync()
    {
        if (!IsMuted) return;
        bool anyOpen = false;
        lock (Lock)
        {
            using var enumerator = new MMDeviceEnumerator();
            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).ToList();
            foreach (var device in devices)
            {
                using (device)
                {
                    try
                    {
                        var volume = device.AudioEndpointVolume;
                        if (volume.Mute) continue;
                        if (MutedByUs.Contains(device.ID))
                        {
                            anyOpen = true; // unmuted elsewhere: respect it
                        }
                        else
                        {
                            volume.Mute = true; // newly connected mic
                            MutedByUs.Add(device.ID);
                        }
                    }
                    catch { }
                }
            }
            if (anyOpen)
            {
                IsMuted = false;
                MutedByUs.Clear();
            }
        }
        if (anyOpen) StateChanged?.Invoke(null, EventArgs.Empty);
    }
}
