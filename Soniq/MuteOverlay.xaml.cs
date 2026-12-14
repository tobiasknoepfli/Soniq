using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Soniq;

/// <summary>
/// A small click-through badge above the taskbar: stays visible while the mic is muted and flashes
/// "Microphone on" briefly after unmuting. It never takes focus, so it cannot interrupt typing or games.
/// </summary>
public partial class MuteOverlay : Window
{
    private static readonly Brush MutedBrush = new SolidColorBrush(Color.FromArgb(0xE6, 0xB9, 0x1C, 0x1C));
    private static readonly Brush LiveBrush = new SolidColorBrush(Color.FromArgb(0xE6, 0x15, 0x80, 0x3D));
    private readonly DispatcherTimer _hide;

    public MuteOverlay()
    {
        InitializeComponent();
        _hide = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _hide.Tick += (_, _) =>
        {
            _hide.Stop();
            Hide();
        };
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            const int GWL_EXSTYLE = -20, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
            SetWindowLong(hwnd, GWL_EXSTYLE, GetWindowLong(hwnd, GWL_EXSTYLE) | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
        };
        SizeChanged += (_, _) => Place();
    }

    public void ShowMuted()
    {
        _hide.Stop();
        Label.Text = "🎙 Microphone muted";
        Pill.Background = MutedBrush;
        Show();
        Place();
    }

    public void FlashLive()
    {
        Label.Text = "🎙 Microphone on";
        Pill.Background = LiveBrush;
        Show();
        Place();
        _hide.Stop();
        _hide.Start();
    }

    private void Place()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Left + (area.Width - ActualWidth) / 2;
        Top = area.Bottom - ActualHeight - 12;
    }

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
}
