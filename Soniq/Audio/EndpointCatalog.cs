using System.Text.RegularExpressions;
using NAudio.CoreAudioApi;
using Soniq.Audio.Interop;

namespace Soniq.Audio;

/// <summary>A snapshot of one audio endpoint (a "device" in the Sound control panel).</summary>
public sealed class EndpointInfo
{
    public required string Id { get; init; }
    public required DataFlow Flow { get; init; }
    public required DeviceState State { get; init; }
    /// <summary>Full name, e.g. "Microphone (USB Audio Device)".</summary>
    public required string Name { get; init; }
    /// <summary>Name of the hardware/driver, e.g. "USB Audio Device".</summary>
    public string DeviceName { get; init; } = "";
    /// <summary>Endpoint role, e.g. "Microphone", "Headset".</summary>
    public string Description { get; init; } = "";
    public Guid ContainerId { get; init; }
    public int FormFactor { get; init; } = 10;
    public string? KsFilterId { get; init; }
    public string? DriverInstanceId { get; init; }
    public bool IsBluetooth { get; init; }
    public bool IsDefault { get; init; }
    public bool IsDefaultCommunications { get; init; }

    public bool IsActive => State == DeviceState.Active;
    public string PnpInstanceId => @"SWD\MMDEVAPI\" + Id;

    /// <summary>Hands-free / headset endpoints of a Bluetooth device (the profile that carries the mic).</summary>
    public bool IsHandsFree => IsBluetooth && ((KsFilterId ?? "").Contains("BTHHFENUM", StringComparison.OrdinalIgnoreCase)
                                              || (DriverInstanceId ?? "").Contains("BTHHFENUM", StringComparison.OrdinalIgnoreCase));

    public string StateText => State switch
    {
        DeviceState.Active => "Ready",
        DeviceState.Disabled => "Disabled",
        DeviceState.Unplugged => IsBluetooth ? "Not connected" : "Unplugged",
        DeviceState.NotPresent => "Not present",
        _ => State.ToString()
    };

    public override string ToString() => Name;
}

public static class EndpointCatalog
{
    private static readonly PropertyKey ContainerIdKey = new(new Guid("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C"), 2);
    private static readonly PropertyKey DeviceDescKey = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 2);
    private static readonly PropertyKey FormFactorKey = new(new Guid("1DA5D803-D492-4EDD-8C23-E0C0FFEE7F0E"), 0);
    // Device instance id of the driver behind the endpoint, as "{1}.HDAUDIO\FUNC_01&...".
    private static readonly PropertyKey DriverInstanceKey = new(new Guid("B3F8FA53-0004-438E-9003-51A46E139BFC"), 2);

    public const DeviceState Visible = DeviceState.Active | DeviceState.Disabled | DeviceState.Unplugged;

    public static List<EndpointInfo> Enumerate(DataFlow flow, DeviceState states = Visible)
    {
        var list = new List<EndpointInfo>();
        using var enumerator = new MMDeviceEnumerator();
        var defaultId = DefaultId(enumerator, flow, Role.Console);
        var commsId = DefaultId(enumerator, flow, Role.Communications);
        foreach (var device in enumerator.EnumerateAudioEndPoints(flow, states))
        {
            try
            {
                list.Add(Build(device, flow, defaultId, commsId));
            }
            catch
            {
                // A single broken endpoint must not hide the others.
            }
            finally
            {
                device.Dispose();
            }
        }
        return list
            .OrderBy(e => StateRank(e.State))
            .ThenByDescending(e => e.IsDefault)
            .ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public static List<EndpointInfo> EnumerateAll(DeviceState states = Visible) =>
        Enumerate(DataFlow.Render, states).Concat(Enumerate(DataFlow.Capture, states)).ToList();

    public static EndpointInfo? Find(string id, DataFlow flow) =>
        Enumerate(flow, DeviceState.All).FirstOrDefault(e => e.Id == id);

    public static DeviceState? GetState(string id)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDevice(id);
            return device.State;
        }
        catch
        {
            return null;
        }
    }

    private static int StateRank(DeviceState state) => state switch
    {
        DeviceState.Active => 0,
        DeviceState.Unplugged => 1,
        DeviceState.Disabled => 2,
        _ => 3
    };

    private static string? DefaultId(MMDeviceEnumerator enumerator, DataFlow flow, Role role)
    {
        try
        {
            if (!enumerator.HasDefaultAudioEndpoint(flow, role)) return null;
            using var device = enumerator.GetDefaultAudioEndpoint(flow, role);
            return device.ID;
        }
        catch
        {
            return null;
        }
    }

    private static EndpointInfo Build(MMDevice device, DataFlow flow, string? defaultId, string? commsId)
    {
        var id = device.ID;
        string name = Safe(() => device.FriendlyName) ?? id;
        string deviceName = Safe(() => device.DeviceFriendlyName) ?? "";
        PropertyStore? props = null;
        try { props = device.Properties; } catch { }

        var description = ReadString(props, DeviceDescKey) ?? "";
        var container = ReadGuid(props, ContainerIdKey);
        var formFactor = ReadInt(props, FormFactorKey) ?? 10;
        var driverRaw = ReadString(props, DriverInstanceKey);

        var ksFilter = CoreAudioNative.GetKsFilterId(id);
        var driverInstance = NormalizeDriverId(driverRaw) ?? DriverIdFromInterfacePath(ksFilter);

        bool bluetooth = (ksFilter ?? "").Contains("bth", StringComparison.OrdinalIgnoreCase)
                         || (driverInstance ?? "").StartsWith("BTH", StringComparison.OrdinalIgnoreCase);

        return new EndpointInfo
        {
            Id = id,
            Flow = flow,
            State = device.State,
            Name = name,
            DeviceName = deviceName,
            Description = description,
            ContainerId = container,
            FormFactor = formFactor,
            KsFilterId = ksFilter,
            DriverInstanceId = driverInstance,
            IsBluetooth = bluetooth,
            IsDefault = id == defaultId,
            IsDefaultCommunications = id == commsId
        };
    }

    private static string? NormalizeDriverId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return Regex.Replace(raw, @"^\{\d+\}\.", "");
    }

    /// <summary>"{2}.\\?\hdaudio#func_01&amp;ven_10ec...#{guid}\name" → "hdaudio\func_01&amp;ven_10ec..."</summary>
    private static string? DriverIdFromInterfacePath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var match = Regex.Match(path, @"\\\\\?\\(.+?)#\{", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value.Replace('#', '\\') : null;
    }

    private static T? Safe<T>(Func<T> get) where T : class
    {
        try { return get(); } catch { return null; }
    }

    private static object? ReadValue(PropertyStore? props, PropertyKey key)
    {
        if (props == null) return null;
        try
        {
            return props.Contains(key) ? props[key].Value : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadString(PropertyStore? props, PropertyKey key) => ReadValue(props, key) as string;

    private static int? ReadInt(PropertyStore? props, PropertyKey key) => ReadValue(props, key) switch
    {
        int i => i,
        uint u => (int)u,
        _ => null
    };

    private static Guid ReadGuid(PropertyStore? props, PropertyKey key) => ReadValue(props, key) switch
    {
        Guid g => g,
        string s when Guid.TryParse(s, out var g) => g,
        _ => Guid.Empty
    };
}
