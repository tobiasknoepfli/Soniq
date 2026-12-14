using System.Runtime.InteropServices;
using System.Text;

namespace Soniq.Audio;

/// <summary>Driver-level device status via cfgmgr32 (what Device Manager shows), no admin needed.</summary>
public sealed record DevNodeStatus(string InstanceId, bool Exists, bool Present, uint ProblemCode, string? Name)
{
    public bool HasProblem => Present && ProblemCode != 0;

    public string ProblemText => ProblemCode switch
    {
        0 => "working properly",
        1 => "is not configured correctly (code 1)",
        3 => "driver may be corrupted or the system is low on memory (code 3)",
        10 => "cannot start (code 10)",
        12 => "cannot find enough free resources (code 12)",
        14 => "needs a restart to work (code 14)",
        18 => "drivers need to be reinstalled (code 18)",
        19 => "has incomplete or damaged registry configuration (code 19)",
        21 => "is being removed (code 21)",
        22 => "is disabled (code 22)",
        24 => "is not present or not working properly (code 24)",
        28 => "has no driver installed (code 28)",
        29 => "is disabled in the firmware (code 29)",
        31 => "is not working properly; Windows cannot load its driver (code 31)",
        32 => "driver service is disabled (code 32)",
        37 => "driver failed to initialize (code 37)",
        38 => "a previous instance of the driver is still loaded (code 38)",
        39 => "driver is corrupt or missing (code 39)",
        43 => "was stopped because it reported problems (code 43)",
        45 => "is not connected (code 45)",
        47 => "is prepared for safe removal (code 47)",
        48 => "driver is blocked from starting (code 48)",
        52 => "driver signature cannot be verified (code 52)",
        _ => $"has a problem (code {ProblemCode})"
    };
}

public static class DevNode
{
    private const int CrSuccess = 0;
    private const uint LocateNormal = 0;
    private const uint LocatePhantom = 1;
    private const uint DrpDeviceDesc = 0x00000001;
    private const uint DrpFriendlyName = 0x0000000D;

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Locate_DevNodeW(out uint devInst, string? deviceId, uint flags);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_DevNode_Status(out uint status, out uint problem, uint devInst, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_DevNode_Registry_PropertyW(uint devInst, uint property, out uint regType, byte[]? buffer, ref uint length, uint flags);

    public static DevNodeStatus Query(string instanceId)
    {
        try
        {
            if (CM_Locate_DevNodeW(out var devInst, instanceId, LocateNormal) == CrSuccess)
            {
                var name = ReadString(devInst, DrpFriendlyName) ?? ReadString(devInst, DrpDeviceDesc);
                if (CM_Get_DevNode_Status(out _, out var problem, devInst, 0) == CrSuccess)
                    return new DevNodeStatus(instanceId, true, true, problem, name);
                return new DevNodeStatus(instanceId, true, false, 0, name);
            }
            if (CM_Locate_DevNodeW(out var phantom, instanceId, LocatePhantom) == CrSuccess)
            {
                var name = ReadString(phantom, DrpFriendlyName) ?? ReadString(phantom, DrpDeviceDesc);
                return new DevNodeStatus(instanceId, true, false, 0, name);
            }
        }
        catch
        {
            // fall through
        }
        return new DevNodeStatus(instanceId, false, false, 0, null);
    }

    private static string? ReadString(uint devInst, uint property)
    {
        uint length = 0;
        CM_Get_DevNode_Registry_PropertyW(devInst, property, out _, null, ref length, 0);
        if (length == 0) return null;
        var buffer = new byte[length];
        if (CM_Get_DevNode_Registry_PropertyW(devInst, property, out _, buffer, ref length, 0) != CrSuccess) return null;
        var text = Encoding.Unicode.GetString(buffer, 0, (int)length).TrimEnd('\0');
        // Device descriptions may come as "@oem12.inf,%desc%;Real name".
        var semicolon = text.LastIndexOf(';');
        return semicolon >= 0 && text.StartsWith('@') ? text[(semicolon + 1)..] : text;
    }
}
