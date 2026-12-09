using System.Drawing;
using System.Windows;
using Forms = System.Windows.Forms;

namespace LiveShelf;

/// <summary>
/// The notification area icon. Every action calls the dock's own commands. WinForms' NotifyIcon
/// re-adds itself when Explorer restarts (the TaskbarCreated message).
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly MainWindow _dock;
    private readonly Icon _image;
    private readonly Forms.ContextMenuStrip _menu = new();
    private readonly Forms.NotifyIcon _icon;

    internal TrayIcon(MainWindow dock)
    {
        _dock = dock;

        var resource = Application.GetResourceStream(
            new Uri("pack://application:,,,/Nook;component/Assets/nook.ico", UriKind.Absolute));
        using (var stream = resource.Stream)
        {
            _image = new Icon(stream, Forms.SystemInformation.SmallIconSize);
        }

        var show = _menu.Items.Add("Show Dock", null, (_, _) => ShowDock());
        var hide = _menu.Items.Add("Hide Dock", null, (_, _) => _dock.SetShelfHidden(true));
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add("Settings", null, (_, _) => SettingsWindow.ShowFor(_dock));
        var restoreAll = _menu.Items.Add("Restore All Windows", null, (_, _) => _dock.RestoreAllShelvedWindows());
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add("Exit Nook", null, (_, _) => Application.Current.Shutdown());
        _menu.Opening += (_, _) =>
        {
            show.Enabled = !_dock.IsDockShown;
            hide.Enabled = _dock.IsDockShown;
            restoreAll.Enabled = _dock.Items.Count > 0;
        };

        _icon = new Forms.NotifyIcon
        {
            Icon = _image,
            Text = "Nook",
            ContextMenuStrip = _menu,
            Visible = true
        };

        // A double click arrives as a click followed by a double click, so it always ends with the dock shown.
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
            {
                ToggleDock();
            }
        };
        _icon.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
            {
                ShowDock();
            }
        };
    }

    internal void ShowDock()
    {
        _dock.SetShelfHidden(false);
        if (_dock.Items.Count == 0)
        {
            // An empty dock stays off screen, so say why nothing appeared.
            _icon.ShowBalloonTip(3000, "Nook is running", "Nothing is shelved yet. Press Ctrl+Alt+S to shelve a window.", Forms.ToolTipIcon.None);
        }
    }

    private void ToggleDock()
    {
        if (_dock.IsDockShown)
        {
            _dock.SetShelfHidden(true);
        }
        else
        {
            ShowDock();
        }
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
        _image.Dispose();
    }
}
