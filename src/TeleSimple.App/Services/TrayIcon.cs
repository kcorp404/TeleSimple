using System.Drawing;
using System.IO;
using System.Windows;
using Forms = System.Windows.Forms;

namespace TeleSimple.Services;

/// <summary>Notification-area icon for background operation (close-to-tray).</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;

    public TrayIcon(Action open, Action quit)
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open TeleSimple", null, (_, _) => open());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => quit());
        _icon = new Forms.NotifyIcon
        {
            Text = "TeleSimple",
            Icon = LoadIcon(),
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) open(); };
    }

    private static Icon LoadIcon()
    {
        var info = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/TeleSimple.ico"));
        if (info == null) return SystemIcons.Application;
        using var s = info.Stream;
        return new Icon(s, Forms.SystemInformation.SmallIconSize);
    }

    public void SetUnread(int count) => _icon.Text = count > 0 ? $"TeleSimple — {count} unread" : "TeleSimple";

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
