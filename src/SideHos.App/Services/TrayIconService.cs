using System.IO;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;
using Microsoft.Win32;

namespace SideHos.App.Services;

/// <summary>
/// Notification-area icon, focusable tray menu, and ShowMo's recording-count
/// icon set. Idle uses ShowMo's theme-aware tray dot; active recordings use
/// ShowMo-Recording-1..9 / 9plus.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Forms.ContextMenuStrip _menu;
    private Drawing.Icon? _currentIcon;
    private int _activeRecordings;
    private bool _disposed;

    public TrayIconService()
    {
        _menu = new Forms.ContextMenuStrip();
        var openItem = new Forms.ToolStripMenuItem("Open SideHos");
        openItem.Click += (_, _) => OpenRequested?.Invoke();
        var closeItem = new Forms.ToolStripMenuItem("Close app");
        closeItem.Click += (_, _) => CloseRequested?.Invoke();
        _menu.Items.Add(openItem);
        _menu.Items.Add(closeItem);

        _notifyIcon = new Forms.NotifyIcon
        {
            ContextMenuStrip = _menu,
            Visible = false,
        };
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
            {
                OpenRequested?.Invoke();
            }
        };

        UpdateRecordingCount(0);
    }

    public event Action? OpenRequested;
    public event Action? CloseRequested;

    public void Show() => _notifyIcon.Visible = true;

    public void UpdateRecordingCount(int activeRecordings)
    {
        if (_disposed)
        {
            return;
        }

        _activeRecordings = Math.Max(0, activeRecordings);
        ApplyIcon();
    }

    public void RefreshTheme()
    {
        if (!_disposed)
        {
            ApplyIcon();
        }
    }

    private void ApplyIcon()
    {
        var path = _activeRecordings > 0
            ? IconPath(_activeRecordings >= 9 ? "ShowMo-Recording-9plus.ico" : $"ShowMo-Recording-{_activeRecordings}.ico")
            : IconPath(SystemUsesLightTheme() ? "ShowMo-Tray-Light.ico" : "ShowMo-Tray-Dark.ico");
        if (path is null)
        {
            return;
        }

        try
        {
            var icon = new Drawing.Icon(path);
            _notifyIcon.Icon = icon;
            _currentIcon?.Dispose();
            _currentIcon = icon;
            _notifyIcon.Text = _activeRecordings > 0
                ? $"SideHos — {_activeRecordings} active recording{(_activeRecordings == 1 ? string.Empty : "s")}"
                : "SideHos";
        }
        catch
        {
            // Keep whatever icon is loaded if the asset is unavailable.
        }
    }

    public static string? ResolveRecordingIconPath(int activeRecordings)
    {
        if (activeRecordings <= 0)
        {
            return IconPath("ShowMo-Idle.ico");
        }

        var name = activeRecordings >= 9 ? "ShowMo-Recording-9plus.ico" : $"ShowMo-Recording-{activeRecordings}.ico";
        return IconPath(name);
    }

    private static string? IconPath(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", fileName);
        return File.Exists(path) ? path : null;
    }

    private static bool SystemUsesLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is int value && value != 0;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
        _currentIcon?.Dispose();
        _currentIcon = null;
    }
}
