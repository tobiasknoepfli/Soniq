using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using Soniq.Audio.Interop;

namespace Soniq.Audio;

/// <summary>Sets default devices and endpoint visibility through Windows' own policy-config API.</summary>
/// <remarks>Soniq 1.0 shelled out to NirSoft SoundVolumeView for this; the native call is faster and needs no extra exe.</remarks>
public static class AudioDefaults
{
    /// <summary>Makes the endpoint the default for every role (console, multimedia, communications).</summary>
    public static void SetDefault(string endpointId)
    {
        SetDefault(endpointId, Role.Console);
        SetDefault(endpointId, Role.Multimedia);
        SetDefault(endpointId, Role.Communications);
    }

    public static void SetDefault(string endpointId, Role role)
    {
        var policy = CoreAudioNative.CreatePolicyConfig();
        try
        {
            int hr = policy.SetDefaultEndpoint(endpointId, (int)role);
            if (hr == unchecked((int)0x80004002))
                throw new InvalidOperationException("Windows does not allow changing the default for this device (Remote Desktop audio, for example, is fixed by the session).");
            Marshal.ThrowExceptionForHR(hr);
        }
        finally
        {
            CoreAudioNative.Release(policy);
        }
    }

    /// <summary>Enables (visible=true) or disables an endpoint, like the Sound control panel does. Returns the HRESULT.</summary>
    public static int SetEndpointVisibility(string endpointId, bool visible)
    {
        try
        {
            var policy = CoreAudioNative.CreatePolicyConfig();
            try { return policy.SetEndpointVisibility(endpointId, visible ? 1 : 0); }
            finally { CoreAudioNative.Release(policy); }
        }
        catch (Exception ex)
        {
            return ex.HResult;
        }
    }

    public static string? TryGetDefaultId(DataFlow flow, Role role)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            if (!enumerator.HasDefaultAudioEndpoint(flow, role)) return null;
            using var device = enumerator.GetDefaultAudioEndpoint(flow, role);
            return device.ID;
        }
        catch
        {
            return null;
        }
    }
}
