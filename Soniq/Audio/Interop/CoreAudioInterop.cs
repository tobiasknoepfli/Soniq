using System.Runtime.InteropServices;

namespace Soniq.Audio.Interop;

// Minimal raw Core Audio / KS interop for the parts NAudio does not cover:
// device topology (to find the KS filter behind an endpoint), IKsControl (Bluetooth
// one-shot connect/disconnect) and IPolicyConfig (default device, endpoint visibility).
// Every method uses PreserveSig so failures come back as HRESULTs, never as exceptions.

internal static class ComIds
{
    public static readonly Guid MMDeviceEnumeratorClsid = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    public static readonly Guid PolicyConfigClsid = new("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9");
    public static readonly Guid DeviceTopologyIid = new("2A07407E-6497-4A18-9787-32F79BD0D98F");
    public static readonly Guid KsControlIid = new("28F54685-06FD-11D2-B27A-00A0C9223196");
    public const uint ClsctxAll = 0x17;
}

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceEnumeratorRaw
{
    [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint stateMask, out IntPtr devices);
    [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDeviceRaw? endpoint);
    [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDeviceRaw? device);
    [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
    [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
}

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceRaw
{
    [PreserveSig] int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? instance);
    [PreserveSig] int OpenPropertyStore(int access, out IntPtr properties);
    [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string? id);
    [PreserveSig] int GetState(out uint state);
}

[ComImport, Guid("2A07407E-6497-4A18-9787-32F79BD0D98F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDeviceTopology
{
    [PreserveSig] int GetConnectorCount(out uint count);
    [PreserveSig] int GetConnector(uint index, out IConnector? connector);
    [PreserveSig] int GetSubunitCount(out uint count);
    [PreserveSig] int GetSubunit(uint index, out IntPtr subunit);
    [PreserveSig] int GetPartById(uint id, out IntPtr part);
    [PreserveSig] int GetDeviceId([MarshalAs(UnmanagedType.LPWStr)] out string? id);
    [PreserveSig] int GetSignalPath(IntPtr from, IntPtr to, [MarshalAs(UnmanagedType.Bool)] bool rejectMixedPaths, out IntPtr parts);
}

[ComImport, Guid("9C2C4058-23F5-41DE-877A-DF3AF236A09E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IConnector
{
    [PreserveSig] int GetConnectorType(out int type);
    [PreserveSig] int GetDataFlow(out int flow);
    [PreserveSig] int ConnectTo(IConnector other);
    [PreserveSig] int Disconnect();
    [PreserveSig] int IsConnected([MarshalAs(UnmanagedType.Bool)] out bool connected);
    [PreserveSig] int GetConnectedTo(out IConnector? other);
    [PreserveSig] int GetConnectorIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string? id);
    [PreserveSig] int GetDeviceIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string? id);
}

[StructLayout(LayoutKind.Sequential)]
internal struct KSPROPERTY
{
    public Guid Set;
    public uint Id;
    public uint Flags;
}

[ComImport, Guid("28F54685-06FD-11D2-B27A-00A0C9223196"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IKsControl
{
    [PreserveSig] int KsProperty(ref KSPROPERTY property, uint propertyLength, IntPtr propertyData, uint dataLength, out uint bytesReturned);
    [PreserveSig] int KsMethod(IntPtr method, uint methodLength, IntPtr methodData, uint dataLength, out uint bytesReturned);
    [PreserveSig] int KsEvent(IntPtr ksEvent, uint eventLength, IntPtr eventData, uint dataLength, out uint bytesReturned);
}

// Undocumented but stable since Windows 7; used by the Sound control panel itself.
[ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPolicyConfig
{
    [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string id, out IntPtr format);
    [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, int useDefault, out IntPtr format);
    [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id);
    [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr endpointFormat, IntPtr mixFormat);
    [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string id, int useDefault, out long defaultPeriod, out long minimumPeriod);
    [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr period);
    [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr mode);
    [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr mode);
    [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, int fxStore, IntPtr key, IntPtr value);
    [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, int fxStore, IntPtr key, IntPtr value);
    [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
    [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string id, int visible);
}

internal static class CoreAudioNative
{
    public static IMMDeviceEnumeratorRaw CreateEnumerator() =>
        (IMMDeviceEnumeratorRaw)Activator.CreateInstance(Type.GetTypeFromCLSID(ComIds.MMDeviceEnumeratorClsid, true)!)!;

    public static IPolicyConfig CreatePolicyConfig() =>
        (IPolicyConfig)Activator.CreateInstance(Type.GetTypeFromCLSID(ComIds.PolicyConfigClsid, true)!)!;

    public static void Release(object? comObject)
    {
        if (comObject != null && Marshal.IsComObject(comObject))
            Marshal.ReleaseComObject(comObject);
    }

    /// <summary>
    /// Returns the device id of the KS filter (the driver-side "adapter" device) behind an endpoint,
    /// e.g. <c>{2}.\\?\bthhfenum#...</c>. This id can be passed to IMMDeviceEnumerator::GetDevice.
    /// </summary>
    public static string? GetKsFilterId(string endpointId)
    {
        IMMDeviceEnumeratorRaw? enumerator = null;
        IMMDeviceRaw? device = null;
        object? topologyObject = null;
        try
        {
            enumerator = CreateEnumerator();
            if (enumerator.GetDevice(endpointId, out device) != 0 || device == null) return null;
            var iid = ComIds.DeviceTopologyIid;
            if (device.Activate(ref iid, ComIds.ClsctxAll, IntPtr.Zero, out topologyObject) != 0) return null;
            if (topologyObject is not IDeviceTopology topology) return null;
            if (topology.GetConnectorCount(out var count) != 0) return null;
            for (uint i = 0; i < count; i++)
            {
                IConnector? connector = null;
                try
                {
                    if (topology.GetConnector(i, out connector) != 0 || connector == null) continue;
                    if (connector.GetDeviceIdConnectedTo(out var id) == 0 && !string.IsNullOrEmpty(id))
                        return id;
                }
                finally { Release(connector); }
            }
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            Release(topologyObject);
            Release(device);
            Release(enumerator);
        }
    }

    public const uint KsPropertyTypeGet = 0x00000001;

    /// <summary>Sends a parameterless KS property request to a KS filter device. Returns the HRESULT.</summary>
    public static int SendKsProperty(string filterDeviceId, Guid propertySet, uint propertyId, uint flags = KsPropertyTypeGet)
    {
        IMMDeviceEnumeratorRaw? enumerator = null;
        IMMDeviceRaw? device = null;
        object? ksObject = null;
        try
        {
            enumerator = CreateEnumerator();
            int hr = enumerator.GetDevice(filterDeviceId, out device);
            if (hr != 0 || device == null) return hr != 0 ? hr : unchecked((int)0x80070490);
            var iid = ComIds.KsControlIid;
            hr = device.Activate(ref iid, ComIds.ClsctxAll, IntPtr.Zero, out ksObject);
            if (hr != 0) return hr;
            if (ksObject is not IKsControl ks) return unchecked((int)0x80004002); // E_NOINTERFACE
            var property = new KSPROPERTY { Set = propertySet, Id = propertyId, Flags = flags };
            return ks.KsProperty(ref property, (uint)Marshal.SizeOf<KSPROPERTY>(), IntPtr.Zero, 0, out _);
        }
        catch (Exception ex)
        {
            return ex.HResult;
        }
        finally
        {
            Release(ksObject);
            Release(device);
            Release(enumerator);
        }
    }
}
