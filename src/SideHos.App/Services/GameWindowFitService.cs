using System.Diagnostics;
using System.Runtime.InteropServices;
using SideHos.App.Services;

namespace SideHos.App.Services;

internal sealed class GameWindowInfo
{
    public IntPtr Handle { get; init; }
    public string Title { get; init; } = string.Empty;
    public string ProcessName { get; init; } = string.Empty;

    public override string ToString()
        => string.IsNullOrEmpty(ProcessName) ? Title : $"{Title} · {ProcessName}";
}

/// <summary>
/// Fits one game window into the free desktop area next to the side panel by
/// removing its frame and moving it to the area rectangle. The original frame
/// style and place are saved so the window can be restored later.
/// </summary>
internal sealed class GameWindowFitService : IDisposable
{
    private const uint EVENT_OBJECT_DESTROY = 0x8001;
    private const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

    private readonly NativeMethods.WinEventProc _winEventProc;
    private IntPtr _target;
    private IntPtr _originalStyle;
    private IntPtr _originalExStyle;
    private RECT _originalRect;
    private bool _hasOriginal;
    private RECT _area;
    private uint _pid;
    private IntPtr _locationHook;
    private IntPtr _destroyHook;
    private bool _disposed;

    public GameWindowFitService()
    {
        _winEventProc = OnWinEvent;
    }

    /// <summary>Raised when the fitted window closes on its own.</summary>
    public event Action? Ended;

    public bool IsFitted => _target != IntPtr.Zero;

    /// <summary>Lists visible top-level windows that can be fitted, sorted by process name.</summary>
    public static IReadOnlyList<GameWindowInfo> GetOpenWindows(IntPtr ownWindow)
    {
        var ownPid = (uint)Environment.ProcessId;
        var results = new List<GameWindowInfo>();

        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (hwnd == ownWindow ||
                !NativeMethods.IsWindowVisible(hwnd) ||
                NativeMethods.IsIconic(hwnd) ||
                NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER) != IntPtr.Zero ||
                NativeMethods.GetWindowTextLengthW(hwnd) <= 0 ||
                NativeMethods.IsWindowCloaked(hwnd))
            {
                return true;
            }

            var exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            if ((exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0)
            {
                return true;
            }

            NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0 || pid == ownPid)
            {
                return true;
            }

            var className = NativeMethods.GetWindowClassName(hwnd);
            if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Windows.UI.Core.CoreWindow")
            {
                return true;
            }

            var title = NativeMethods.GetWindowTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title))
            {
                return true;
            }

            var processName = string.Empty;
            try
            {
                processName = Process.GetProcessById((int)pid).ProcessName;
            }
            catch
            {
                // The process may exit while the list is built.
            }

            results.Add(new GameWindowInfo
            {
                Handle = hwnd,
                Title = title,
                ProcessName = processName,
            });
            return true;
        }, IntPtr.Zero);

        return results
            .OrderBy(item => item.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Removes the frame from a window and moves it to the area rectangle.</summary>
    public bool Fit(IntPtr hwnd, RECT area)
    {
        if (_disposed || hwnd == IntPtr.Zero || area.IsEmpty || !NativeMethods.IsWindow(hwnd))
        {
            return false;
        }

        Restore();

        _target = hwnd;
        _area = area;
        _originalStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_STYLE);
        _originalExStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE);
        if (!NativeMethods.GetWindowRect(hwnd, out _originalRect))
        {
            ClearTarget();
            return false;
        }

        _hasOriginal = true;
        NativeMethods.GetWindowThreadProcessId(hwnd, out _pid);

        // A maximized window keeps its maximized bounds until it is restored.
        if (NativeMethods.IsZoomed(hwnd))
        {
            NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);
        }

        if (!Apply(forceFrameChange: true))
        {
            Restore();
            return false;
        }

        NativeMethods.SetForegroundWindow(hwnd);
        HookEvents();
        return true;
    }

    /// <summary>Keeps the fitted window in the area when the panel or display changes.</summary>
    public void UpdateBounds(RECT area)
    {
        if (_target == IntPtr.Zero || area.IsEmpty)
        {
            return;
        }

        _area = area;
        Apply(forceFrameChange: false);
    }

    /// <summary>Puts the fitted window back to its saved frame style and place.</summary>
    public void Restore()
    {
        var hwnd = _target;
        var style = _originalStyle;
        var exStyle = _originalExStyle;
        var rect = _originalRect;
        var hasOriginal = _hasOriginal;

        ClearTarget();

        if (hwnd == IntPtr.Zero || !hasOriginal || !NativeMethods.IsWindow(hwnd))
        {
            return;
        }

        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_STYLE, style);
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, exStyle);
        NativeMethods.ResetWindowCorners(hwnd);
        NativeMethods.SetWindowPos(
            hwnd,
            IntPtr.Zero,
            rect.Left,
            rect.Top,
            rect.Width,
            rect.Height,
            NativeMethods.SWP_NOZORDER |
            NativeMethods.SWP_NOACTIVATE |
            NativeMethods.SWP_NOOWNERZORDER |
            NativeMethods.SWP_FRAMECHANGED);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Restore();
        _disposed = true;
    }

    private bool Apply(bool forceFrameChange)
    {
        var hwnd = _target;
        if (hwnd == IntPtr.Zero || _area.IsEmpty)
        {
            return false;
        }

        if (!NativeMethods.IsWindow(hwnd))
        {
            ClearTarget();
            Ended?.Invoke();
            return false;
        }

        if (NativeMethods.IsIconic(hwnd))
        {
            // Leave a minimized window alone; it is fitted again when restored.
            return true;
        }

        var currentStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_STYLE).ToInt64();
        var frameBits = NativeMethods.WS_CAPTION |
                        NativeMethods.WS_THICKFRAME |
                        NativeMethods.WS_MINIMIZEBOX |
                        NativeMethods.WS_MAXIMIZEBOX |
                        NativeMethods.WS_SYSMENU |
                        NativeMethods.WS_BORDER |
                        NativeMethods.WS_DLGFRAME;
        var fittedStyle = (currentStyle & ~frameBits) | NativeMethods.WS_POPUP;
        var styleChanged = fittedStyle != currentStyle;

        var rectMatches = NativeMethods.GetWindowRect(hwnd, out var current) &&
                          current.Left == _area.Left &&
                          current.Top == _area.Top &&
                          current.Right == _area.Right &&
                          current.Bottom == _area.Bottom;
        if (!styleChanged && rectMatches && !forceFrameChange)
        {
            return true;
        }

        if (styleChanged)
        {
            var previous = NativeMethods.SetWindowLongPtr(
                hwnd, NativeMethods.GWL_STYLE, new IntPtr(fittedStyle));
            if (previous == IntPtr.Zero && Marshal.GetLastWin32Error() != 0)
            {
                return false;
            }
        }

        NativeMethods.RemoveRoundedCorners(hwnd);
        return NativeMethods.SetWindowPos(
            hwnd,
            IntPtr.Zero,
            _area.Left,
            _area.Top,
            _area.Width,
            _area.Height,
            NativeMethods.SWP_NOZORDER |
            NativeMethods.SWP_NOACTIVATE |
            NativeMethods.SWP_NOOWNERZORDER |
            NativeMethods.SWP_FRAMECHANGED);
    }

    private void HookEvents()
    {
        UnhookEvents();
        _locationHook = NativeMethods.SetWinEventHook(
            EVENT_OBJECT_LOCATIONCHANGE,
            EVENT_OBJECT_LOCATIONCHANGE,
            IntPtr.Zero,
            _winEventProc,
            _pid,
            0,
            WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        _destroyHook = NativeMethods.SetWinEventHook(
            EVENT_OBJECT_DESTROY,
            EVENT_OBJECT_DESTROY,
            IntPtr.Zero,
            _winEventProc,
            _pid,
            0,
            WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
    }

    private void UnhookEvents()
    {
        if (_locationHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_locationHook);
            _locationHook = IntPtr.Zero;
        }

        if (_destroyHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_destroyHook);
            _destroyHook = IntPtr.Zero;
        }
    }

    private void OnWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (hwnd == IntPtr.Zero || hwnd != _target)
        {
            return;
        }

        if (eventType == EVENT_OBJECT_DESTROY)
        {
            ClearTarget();
            Ended?.Invoke();
            return;
        }

        Apply(forceFrameChange: false);
    }

    private void ClearTarget()
    {
        _target = IntPtr.Zero;
        _hasOriginal = false;
        _pid = 0;
        _area = default;
        UnhookEvents();
    }
}
