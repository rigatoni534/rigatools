using System.Drawing;
using System.Windows;
using Forms = System.Windows.Forms;

namespace Rigatools.Desktop;

/// <summary>Notification-area icon and its menu.</summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;

    public TrayIcon()
    {
        using var stream = System.Windows.Application.GetResourceStream(
            new Uri("pack://application:,,,/Assets/rigatools.ico"))?.Stream;
        var icon = stream is not null ? new Icon(stream) : SystemIcons.Application;

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Show", null, (_, _) => ShowRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add("Copy address", null, (_, _) => CopyAddressRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add("Copy token", null, (_, _) => CopyTokenRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add("Restart server", null, (_, _) => RestartServerRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => QuitRequested?.Invoke(this, EventArgs.Empty));

        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = icon,
            Text = "Rigatools",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _notifyIcon.DoubleClick += (_, _) => ShowRequested?.Invoke(this, EventArgs.Empty);
    }

    public event EventHandler? ShowRequested;
    public event EventHandler? CopyAddressRequested;
    public event EventHandler? CopyTokenRequested;
    public event EventHandler? RestartServerRequested;
    public event EventHandler? QuitRequested;

    public void SetTooltip(string text)
    {
        if (text.Length > 63)
        {
            text = text[..60] + "...";
        }

        _notifyIcon.Text = text;
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        var menu = _notifyIcon.ContextMenuStrip;
        _notifyIcon.Dispose();
        menu?.Dispose();
    }
}
