using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using WpfApplication = System.Windows.Application;

namespace LanSpeaker;

/// <summary>
/// System-tray icon with a "Show LAN-Speaker" / "Exit" menu and double-click
/// restore. Closing the window only hides it; Exit owns full disposal.
/// </summary>
public sealed class TrayIconManager : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly Icon _icon;
    private readonly bool _ownsIcon;
    private bool _disposed;

    public TrayIconManager()
    {
        (_icon, _ownsIcon) = LoadIcon();
        _menu = new ContextMenuStrip();
        var showItem = new ToolStripMenuItem("Show LAN-Speaker");
        var exitItem = new ToolStripMenuItem("Exit");
        showItem.Click += (_, _) => ShowRequested?.Invoke();
        exitItem.Click += (_, _) => ExitRequested?.Invoke();
        _menu.Items.Add(showItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(exitItem);

        _notifyIcon = new NotifyIcon
        {
            Icon = _icon,
            Text = "LAN-Speaker - Windows sender",
            Visible = true,
            ContextMenuStrip = _menu,
        };
        _notifyIcon.DoubleClick += (_, _) => ShowRequested?.Invoke();
    }

    /// <summary>Raised when the user wants the main window shown again.</summary>
    public event Action? ShowRequested;

    /// <summary>Raised when the user chooses the real Exit command.</summary>
    public event Action? ExitRequested;

    public void ShowBalloon(string title, string text)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _notifyIcon.ShowBalloonTip(3000, title, text, ToolTipIcon.Info);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or ObjectDisposedException)
        {
            // Balloon tips are best effort (they can be disabled by the OS).
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _notifyIcon.Visible = false;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            // Already gone.
        }

        _notifyIcon.Dispose();
        _menu.Dispose();
        if (_ownsIcon)
        {
            _icon.Dispose();
        }
    }

    private static (Icon Icon, bool OwnsIcon) LoadIcon()
    {
        try
        {
            var resource = WpfApplication.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute));
            if (resource?.Stream is { } stream)
            {
                using (stream)
                {
                    return (new Icon(stream), true);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UriFormatException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            // Fall back to the stock application icon below.
        }

        return (SystemIcons.Application, false);
    }
}
