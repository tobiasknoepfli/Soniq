using System.Drawing;
using System.Windows.Forms;

namespace Soniq.Common;

/// <summary>The notification-area icon: shows mute state, opens Soniq, and keeps it running in the background.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly Icon _normal;
    private readonly Icon _muted;
    private readonly ToolStripMenuItem _muteItem;

    public event EventHandler? OpenRequested;
    public event EventHandler? MuteRequested;
    public event EventHandler? ExitRequested;

    public TrayIcon()
    {
        using var stream = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/logo.ico"))!.Stream;
        _normal = new Icon(stream, SystemInformation.SmallIconSize);
        _muted = WithMuteBadge(_normal);

        _muteItem = new ToolStripMenuItem("Mute microphone", null, (_, _) => MuteRequested?.Invoke(this, EventArgs.Empty));
        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem("Open Soniq", null, (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty)) { Font = new Font(menu.Font, System.Drawing.FontStyle.Bold) });
        menu.Items.Add(_muteItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Exit", null, (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty)));

        _icon = new NotifyIcon { Icon = _normal, Text = "Soniq", ContextMenuStrip = menu, Visible = true };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) OpenRequested?.Invoke(this, EventArgs.Empty);
        };
    }

    public void SetMuted(bool muted, string hotkey)
    {
        _icon.Icon = muted ? _muted : _normal;
        _muteItem.Checked = muted;
        _muteItem.Text = hotkey == "Off" ? "Mute microphone" : $"Mute microphone ({hotkey})";
        _icon.Text = muted ? "Soniq: microphone muted" : "Soniq";
    }

    public void ShowBalloon(string title, string text) => _icon.ShowBalloonTip(3000, title, text, ToolTipIcon.Info);

    private static Icon WithMuteBadge(Icon source)
    {
        using var bmp = source.ToBitmap();
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            int d = bmp.Width * 5 / 8;
            var rect = new Rectangle(bmp.Width - d, bmp.Height - d, d - 1, d - 1);
            using var red = new SolidBrush(Color.FromArgb(239, 68, 68));
            g.FillEllipse(red, rect);
            using var white = new Pen(Color.White, Math.Max(1.5f, d / 6f));
            g.DrawLine(white, rect.Left + d / 4f, rect.Top + d / 4f, rect.Right - d / 4f, rect.Bottom - d / 4f);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _normal.Dispose();
    }
}
