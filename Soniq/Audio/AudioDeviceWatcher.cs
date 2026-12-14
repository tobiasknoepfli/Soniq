using System.Windows.Threading;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace Soniq.Audio;

/// <summary>Raises <see cref="Changed"/> (debounced, on the UI thread) when devices appear, vanish, change state or default.</summary>
public sealed class AudioDeviceWatcher : IMMNotificationClient, IDisposable
{
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly DispatcherTimer _debounce;
    private bool _registered;

    public event EventHandler? Changed;

    public AudioDeviceWatcher(Dispatcher dispatcher)
    {
        _debounce = new DispatcherTimer(TimeSpan.FromMilliseconds(700), DispatcherPriority.Background, (_, _) =>
        {
            _debounce!.Stop();
            Changed?.Invoke(this, EventArgs.Empty);
        }, dispatcher);
        _debounce.Stop();
        _registered = _enumerator.RegisterEndpointNotificationCallback(this) == 0;
    }

    private void Signal() => _debounce.Dispatcher.BeginInvoke(() =>
    {
        _debounce.Stop();
        _debounce.Start();
    });

    public void OnDeviceStateChanged(string deviceId, DeviceState newState) => Signal();
    public void OnDeviceAdded(string pwstrDeviceId) => Signal();
    public void OnDeviceRemoved(string deviceId) => Signal();
    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId) => Signal();
    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

    public void Dispose()
    {
        _debounce.Stop();
        if (_registered)
        {
            try { _enumerator.UnregisterEndpointNotificationCallback(this); } catch { }
            _registered = false;
        }
        _enumerator.Dispose();
    }
}
