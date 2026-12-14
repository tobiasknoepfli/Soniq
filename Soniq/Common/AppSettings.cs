using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace Soniq.Common;

/// <summary>User settings, stored as JSON in %APPDATA%\Soniq\settings.json.</summary>
public sealed class AppSettings
{
    private static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Soniq");
    private static readonly string FilePath = Path.Combine(Folder, "settings.json");
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static AppSettings Current { get; } = Load();

    /// <summary>Global shortcut for mic mute: MOD_* flags and a virtual-key code. Key 0 = off.</summary>
    public uint MuteHotkeyModifiers { get; set; } = GlobalHotkey.ModControl | GlobalHotkey.ModAlt;
    public int MuteHotkeyKey { get; set; } = 0x4D; // M
    public bool ShowMuteOverlay { get; set; } = true;
    public bool CloseToTray { get; set; } = true;

    /// <summary>Bluetooth headsets that dropped are reconnected automatically.</summary>
    public bool BluetoothAutoReconnect { get; set; } = true;

    /// <summary>Hands-free endpoints Soniq disabled for "music quality", as "containerId|endpointId", so they can always be re-enabled.</summary>
    public List<string> DisabledHandsFreeEndpoints { get; set; } = new();


    public static event EventHandler? Changed;

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Settings are a convenience; never fail the app over them.
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch { }
        return new AppSettings();
    }

    /// <summary>Starts Soniq (in the tray) when the user signs in. Stored in the registry, not the JSON file.</summary>
    public static bool StartWithWindows
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue("Soniq") is string;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue("Soniq", $"\"{Environment.ProcessPath}\" --tray");
            else key.DeleteValue("Soniq", false);
        }
    }
}
