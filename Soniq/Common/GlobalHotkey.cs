using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace Soniq.Common;

/// <summary>A system-wide keyboard shortcut (RegisterHotKey) that works while other apps have focus.</summary>
public sealed class GlobalHotkey : IDisposable
{
    public const uint ModAlt = 0x1, ModControl = 0x2, ModShift = 0x4, ModWin = 0x8;
    private const uint ModNoRepeat = 0x4000;
    private const int WmHotkey = 0x0312;

    private readonly HwndSource _source;
    private readonly int _id;
    private bool _registered;

    public event EventHandler? Pressed;

    public GlobalHotkey(HwndSource source, int id)
    {
        _source = source;
        _id = id;
        _source.AddHook(Hook);
    }

    /// <summary>Registers the shortcut; returns false if another app already owns it.</summary>
    public bool Register(uint modifiers, int virtualKey)
    {
        Unregister();
        if (virtualKey == 0) return true;
        _registered = RegisterHotKey(_source.Handle, _id, modifiers | ModNoRepeat, (uint)virtualKey);
        return _registered;
    }

    public void Unregister()
    {
        if (_registered) UnregisterHotKey(_source.Handle, _id);
        _registered = false;
    }

    private IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == _id)
        {
            Pressed?.Invoke(this, EventArgs.Empty);
            handled = true;
        }
        return IntPtr.Zero;
    }

    public static string Describe(uint modifiers, int virtualKey)
    {
        if (virtualKey == 0) return "Off";
        var parts = new List<string>();
        if ((modifiers & ModControl) != 0) parts.Add("Ctrl");
        if ((modifiers & ModAlt) != 0) parts.Add("Alt");
        if ((modifiers & ModShift) != 0) parts.Add("Shift");
        if ((modifiers & ModWin) != 0) parts.Add("Win");
        var key = KeyInterop.KeyFromVirtualKey(virtualKey);
        parts.Add(key switch
        {
            >= Key.D0 and <= Key.D9 => ((int)(key - Key.D0)).ToString(),
            Key.OemPlus => "+",
            Key.OemMinus => "-",
            _ => key.ToString()
        });
        return string.Join("+", parts);
    }

    public void Dispose()
    {
        Unregister();
        _source.RemoveHook(Hook);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
