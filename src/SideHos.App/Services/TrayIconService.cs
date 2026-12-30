using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SideHos.App.Services;

/// <summary>
/// Native notification-area icon, focusable tray menu, and ShowMo's
/// recording-count icon set. Idle uses ShowMo's theme-aware tray dot; active
/// recordings use ShowMo-Recording-1..9 / 9plus.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private const uint IconId = 1;
    private const uint NimAdd = 0;
    private const uint NimModify = 1;
    private const uint NimDelete = 2;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint MfString = 0x00000000;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmNoNotify = 0x0080;
    private const uint TpmReturnCmd = 0x0100;
    private const uint WmNull = 0x0000;
    private const int WmLButtonUp = 0x0202;
    private const int WmRButtonUp = 0x0205;
    private const int WmContextMenu = 0x007B;
    private const uint OpenCommand = 1;
    private const uint CloseCommand = 2;
    private const uint ImageIcon = 1;
    private const uint LrLoadFromFile = 0x00000010;
    private const int SmCxSmIcon = 49;
    private const int SmCySmIcon = 50;

    public const uint CallbackMessage = 0x8001; // WM_APP + 1
    public static readonly uint TaskbarCreatedMessage = RegisterWindowMessageW("TaskbarCreated");

    private readonly IntPtr _hwnd;
    private IntPtr _menu;
    private IntPtr _icon;
    private bool _ownsIcon;
    private string? _iconPath;
    private int _activeRecordings;
    private bool _added;
    private bool _disposed;

    public TrayIconService(IntPtr hwnd)
    {
        _hwnd = hwnd;

        _menu = CreatePopupMenu();
        if (_menu != IntPtr.Zero)
        {
            AppendMenuW(_menu, MfString, new UIntPtr(OpenCommand), "Open SideHos");
            AppendMenuW(_menu, MfString, new UIntPtr(CloseCommand), "Close app");
        }

        UpdateIcon();
    }

    public event Action? OpenRequested;
    public event Action? CloseRequested;

    /// <summary>Adds the icon to the notification area through the shell.</summary>
    public void Show()
    {
        if (_disposed || _added)
        {
            return;
        }

        if (SendIcon(NimAdd, NifMessage | NifIcon | NifTip, Tooltip()))
        {
            _added = true;
        }
    }

    /// <summary>Re-adds the icon after Explorer restarts and broadcasts TaskbarCreated.</summary>
    public void HandleTaskbarCreated()
    {
        if (_disposed)
        {
            return;
        }

        _added = false;
        Show();
    }

    /// <summary>Handles a tray icon callback message on the owner window.</summary>
    public void HandleCallback(IntPtr lParam)
    {
        if (_disposed)
        {
            return;
        }

        var mouseMessage = (int)(lParam.ToInt64() & 0xFFFF);
        if (mouseMessage == WmLButtonUp)
        {
            OpenRequested?.Invoke();
        }
        else if (mouseMessage is WmRButtonUp or WmContextMenu)
        {
            ShowMenu();
        }
    }

    public void UpdateRecordingCount(int activeRecordings)
    {
        if (_disposed)
        {
            return;
        }

        _activeRecordings = Math.Max(0, activeRecordings);
        UpdateIcon();
    }

    public void RefreshTheme()
    {
        if (!_disposed)
        {
            UpdateIcon();
        }
    }

    private void UpdateIcon()
    {
        if (_disposed || _hwnd == IntPtr.Zero)
        {
            return;
        }

        var path = _activeRecordings > 0
            ? IconPath(_activeRecordings >= 9 ? "ShowMo-Recording-9plus.ico" : $"ShowMo-Recording-{_activeRecordings}.ico")
            : IconPath(SystemUsesLightTheme() ? "ShowMo-Tray-Light.ico" : "ShowMo-Tray-Dark.ico");

        if (path != _iconPath || _icon == IntPtr.Zero)
        {
            var loaded = LoadIcon(path);
            if (loaded.Handle != IntPtr.Zero)
            {
                var oldIcon = _icon;
                var oldOwned = _ownsIcon;
                _icon = loaded.Handle;
                _ownsIcon = loaded.Owned;
                _iconPath = path;
                if (oldIcon != IntPtr.Zero && oldOwned)
                {
                    DestroyIcon(oldIcon);
                }
            }
        }

        if (_added && _icon != IntPtr.Zero)
        {
            SendIcon(NimModify, NifIcon | NifTip, Tooltip());
        }
    }

    private bool SendIcon(uint message, uint flags, string tip)
    {
        if (_hwnd == IntPtr.Zero || _icon == IntPtr.Zero)
        {
            return false;
        }

        var data = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = IconId,
            uFlags = flags,
            uCallbackMessage = CallbackMessage,
            hIcon = _icon,
            szTip = tip,
            szInfo = string.Empty,
            szInfoTitle = string.Empty,
        };
        return Shell_NotifyIconW(message, ref data);
    }

    private string Tooltip() => _activeRecordings > 0
        ? $"SideHos — {_activeRecordings} active recording{(_activeRecordings == 1 ? string.Empty : "s")}"
        : "SideHos";

    private void ShowMenu()
    {
        if (_menu == IntPtr.Zero || _hwnd == IntPtr.Zero || !GetCursorPos(out var point))
        {
            return;
        }

        NativeMethods.SetForegroundWindow(_hwnd);
        var command = TrackPopupMenuEx(
            _menu,
            TpmReturnCmd | TpmRightButton | TpmNoNotify,
            point.X,
            point.Y,
            _hwnd,
            IntPtr.Zero);
        PostMessageW(_hwnd, WmNull, IntPtr.Zero, IntPtr.Zero);

        if (command == (int)OpenCommand)
        {
            OpenRequested?.Invoke();
        }
        else if (command == (int)CloseCommand)
        {
            CloseRequested?.Invoke();
        }
    }

    private static (IntPtr Handle, bool Owned) LoadIcon(string? path)
    {
        if (path is not null)
        {
            var handle = LoadImageW(
                IntPtr.Zero,
                path,
                ImageIcon,
                GetSystemMetrics(SmCxSmIcon),
                GetSystemMetrics(SmCySmIcon),
                LrLoadFromFile);
            if (handle != IntPtr.Zero)
            {
                return (handle, true);
            }
        }

        return (LoadIconW(IntPtr.Zero, new IntPtr(32512)), false);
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

        if (_added)
        {
            SendIcon(NimDelete, 0, string.Empty);
            _added = false;
        }

        _disposed = true;

        if (_icon != IntPtr.Zero)
        {
            if (_ownsIcon)
            {
                DestroyIcon(_icon);
            }

            _icon = IntPtr.Zero;
        }

        if (_menu != IntPtr.Zero)
        {
            DestroyMenu(_menu);
            _menu = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;

        public uint dwState;
        public uint dwStateMask;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;

        public uint uTimeoutOrVersion;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;

        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "Shell_NotifyIconW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegisterWindowMessageW")]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreatePopupMenu")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "AppendMenuW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string lpNewItem);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "TrackPopupMenuEx")]
    private static extern int TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "LoadImageW", SetLastError = true)]
    private static extern IntPtr LoadImageW(IntPtr hInst, string name, uint type, int cx, int cy, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "LoadIconW")]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);
}
