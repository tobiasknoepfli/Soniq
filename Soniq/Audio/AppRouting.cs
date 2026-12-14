using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace Soniq.Audio;

/// <summary>An app that has (or had) an audio session, with its own output/input choice.</summary>
public sealed class AudioApp
{
    public required string Key { get; init; }            // exe path, or process name when the path is hidden
    public required string Name { get; init; }
    public string? ExePath { get; init; }
    public required List<int> ProcessIds { get; init; }
    public bool IsPlaying { get; init; }
    public bool UsesMicrophone { get; init; }
    public string? OutputId { get; init; }               // null = follows the Windows default
    public string? InputId { get; init; }
}

/// <summary>
/// Per-app default devices, the same feature as Settings › System › Sound › Volume mixer › App. It is not a
/// public Windows API: Windows exposes it through the internal AudioPolicyConfig activation factory, so
/// everything here fails soft and reports <see cref="IsSupported"/> = false when Windows changes it.
/// </summary>
public static unsafe class AppRouting
{
    private const string ClassName = "Windows.Media.Internal.AudioPolicyConfig";
    private static readonly Guid[] FactoryIids =
    {
        new("ab3d4648-e242-459f-b02f-541c70306324"), // Windows 10 21H2+ / Windows 11
        new("2a59116d-6c4f-45e0-a74f-707e3fef9258")  // Windows 10 1803–21H1
    };

    // Vtable slots: IUnknown (3) + IInspectable (3) + 19 volume/chat methods we do not use.
    private const int SlotSetPersisted = 25;
    private const int SlotGetPersisted = 26;
    private const int SlotClearAll = 27;

    private const string RenderInterface = "{e6327cad-dcec-4949-ae8a-991e976a79d2}";
    private const string CaptureInterface = "{2eef81be-33fa-4800-9670-1cd474972c3f}";
    private const string MmDevApiPrefix = @"\\?\SWD#MMDEVAPI#";

    private static IntPtr _factory;
    private static bool _initialized;

    public static bool IsSupported => Factory != IntPtr.Zero;

    private static IntPtr Factory
    {
        get
        {
            if (_initialized) return _factory;
            _initialized = true;
            IntPtr hClass = IntPtr.Zero;
            try
            {
                if (WindowsCreateString(ClassName, ClassName.Length, out hClass) != 0) return IntPtr.Zero;
                foreach (var iid in FactoryIids)
                {
                    var id = iid;
                    if (RoGetActivationFactory(hClass, ref id, out var factory) == 0 && factory != IntPtr.Zero)
                    {
                        _factory = factory;
                        break;
                    }
                }
            }
            catch
            {
                _factory = IntPtr.Zero;
            }
            finally
            {
                if (hClass != IntPtr.Zero) WindowsDeleteString(hClass);
            }
            return _factory;
        }
    }

    private static IntPtr Slot(int index) => (*(IntPtr**)Factory)[index];

    /// <summary>Routes the process to an endpoint, or back to the Windows default when endpointId is null.</summary>
    public static void SetDevice(int processId, DataFlow flow, string? endpointId)
    {
        if (!IsSupported) throw new NotSupportedException("This Windows version does not offer per-app audio devices.");
        IntPtr hDevice = IntPtr.Zero;
        try
        {
            if (endpointId != null)
            {
                var path = MmDevApiPrefix + endpointId + "#" + (flow == DataFlow.Render ? RenderInterface : CaptureInterface);
                Marshal.ThrowExceptionForHR(WindowsCreateString(path, path.Length, out hDevice));
            }
            var set = (delegate* unmanaged[Stdcall]<IntPtr, uint, int, int, IntPtr, int>)Slot(SlotSetPersisted);
            // Console and Multimedia: the roles apps use for normal playback and recording.
            foreach (var role in new[] { Role.Console, Role.Multimedia })
                Marshal.ThrowExceptionForHR(set(Factory, (uint)processId, (int)flow, (int)role, hDevice));
        }
        finally
        {
            if (hDevice != IntPtr.Zero) WindowsDeleteString(hDevice);
        }
    }

    /// <summary>The endpoint id the process is routed to, or null when it follows the Windows default.</summary>
    public static string? GetDevice(int processId, DataFlow flow)
    {
        if (!IsSupported) return null;
        var get = (delegate* unmanaged[Stdcall]<IntPtr, uint, int, int, IntPtr*, int>)Slot(SlotGetPersisted);
        IntPtr hDevice = IntPtr.Zero;
        try
        {
            if (get(Factory, (uint)processId, (int)flow, (int)Role.Multimedia, &hDevice) != 0 || hDevice == IntPtr.Zero) return null;
            var raw = WindowsGetStringRawBuffer(hDevice, out uint length);
            var path = new string((char*)raw, 0, (int)length);
            return EndpointIdFromPath(path);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hDevice != IntPtr.Zero) WindowsDeleteString(hDevice);
        }
    }

    /// <summary>Puts every app back on the Windows default devices.</summary>
    public static void ResetAll()
    {
        if (!IsSupported) throw new NotSupportedException("This Windows version does not offer per-app audio devices.");
        var clear = (delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(SlotClearAll);
        Marshal.ThrowExceptionForHR(clear(Factory));
    }

    internal static string? EndpointIdFromPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        int start = path.IndexOf(MmDevApiPrefix, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return path;
        start += MmDevApiPrefix.Length;
        int end = path.IndexOf('#', start);
        return end < 0 ? path[start..] : path[start..end];
    }

    // ---------------------------------------------------------------- which apps use audio

    /// <summary>Apps with an audio session on any connected output or input, grouped by program.</summary>
    public static List<AudioApp> GetApps()
    {
        var sessions = new Dictionary<int, (bool Playing, bool Mic)>();
        using (var enumerator = new MMDeviceEnumerator())
        {
            foreach (var flow in new[] { DataFlow.Render, DataFlow.Capture })
            foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
            {
                using (device)
                {
                    try
                    {
                        var list = device.AudioSessionManager.Sessions;
                        for (int i = 0; i < list.Count; i++)
                        {
                            using var s = list[i];
                            if (s.IsSystemSoundsSession) continue;
                            int pid = (int)s.GetProcessID;
                            if (pid == 0 || pid == Environment.ProcessId) continue;
                            sessions.TryGetValue(pid, out var st);
                            if (flow == DataFlow.Render) st.Playing |= s.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive;
                            else st.Mic = true;
                            sessions[pid] = st;
                        }
                    }
                    catch
                    {
                        // Some drivers do not expose a session manager; skip that device.
                    }
                }
            }
        }

        var apps = new Dictionary<string, (string Name, string? Path, List<int> Pids, bool Playing, bool Mic)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (pid, st) in sessions)
        {
            string name, key;
            string? path = null;
            try
            {
                using var p = Process.GetProcessById(pid);
                try { path = p.MainModule?.FileName; } catch { /* elevated or protected process */ }
                name = Describe(p.ProcessName, path);
                key = path ?? p.ProcessName;
            }
            catch
            {
                continue; // exited meanwhile
            }
            apps.TryGetValue(key, out var a);
            a.Name = name;
            a.Path = path;
            (a.Pids ??= new List<int>()).Add(pid);
            a.Playing |= st.Playing;
            a.Mic |= st.Mic;
            apps[key] = a;
        }

        return apps.Select(kv => new AudioApp
            {
                Key = kv.Key,
                Name = kv.Value.Name,
                ExePath = kv.Value.Path,
                ProcessIds = kv.Value.Pids,
                IsPlaying = kv.Value.Playing,
                UsesMicrophone = kv.Value.Mic,
                OutputId = kv.Value.Pids.Select(p => GetDevice(p, DataFlow.Render)).FirstOrDefault(id => id != null),
                InputId = kv.Value.Pids.Select(p => GetDevice(p, DataFlow.Capture)).FirstOrDefault(id => id != null)
            })
            .OrderByDescending(a => a.IsPlaying)
            .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>Applies a choice to every running process of the app (browsers play from several processes).</summary>
    public static void SetAppDevice(AudioApp app, DataFlow flow, string? endpointId)
    {
        var pids = new HashSet<int>(app.ProcessIds);
        if (app.ExePath != null)
        {
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(app.ExePath)))
            {
                using (p) pids.Add(p.Id);
            }
        }
        Exception? last = null;
        int ok = 0;
        foreach (var pid in pids)
        {
            try { SetDevice(pid, flow, endpointId); ok++; }
            catch (Exception ex) { last = ex; }
        }
        if (ok == 0 && last != null) throw last;
    }

    private static string Describe(string processName, string? path)
    {
        if (path != null)
        {
            try
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                if (!string.IsNullOrWhiteSpace(info.FileDescription)) return info.FileDescription.Trim();
            }
            catch { }
        }
        return processName;
    }

    // ---------------------------------------------------------------- WinRT string / activation helpers

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string sourceString, int length, out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);
}
