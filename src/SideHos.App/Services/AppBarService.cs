using System.Runtime.InteropServices;

namespace SideHos.App.Services;

/// <summary>
/// Registers a true Windows appbar on the right edge of a monitor. The shell
/// shrinks the work area, so other windows maximize in the space that remains.
/// </summary>
public sealed class AppBarService : IDisposable
{
    public const int CallbackMessage = 0x8000 + 0x21;

    private const uint ABM_NEW = 0x0000;
    private const uint ABM_REMOVE = 0x0001;
    private const uint ABM_QUERYPOS = 0x0002;
    private const uint ABM_SETPOS = 0x0003;
    private const uint ABE_RIGHT = 2;
    private const int ABN_POSCHANGED = 0x0001;

    private readonly IntPtr _windowHandle;
    private bool _registered;
    private bool _updating;
    private RECT? _lastMonitor;
    private int _lastWidthPx;
    private bool _disposed;

    public AppBarService(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero)
        {
            throw new ArgumentException("A valid window handle is required.", nameof(windowHandle));
        }

        _windowHandle = windowHandle;
    }

    /// <summary>Raised when the shell asks appbars to re-query their position (taskbar moved, display changed...).</summary>
    public event Action? PositionChanged;

    public RECT? ReservedRect { get; private set; }

    public bool IsRegistered => _registered;

    /// <summary>
    /// Reserves a strip on the right side of <paramref name="monitorBounds"/>.
    /// All coordinates are physical pixels.
    /// </summary>
    public RECT Reserve(RECT monitorBounds, int widthPx)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (widthPx <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(widthPx));
        }

        if (_updating)
        {
            return ReservedRect ?? RECT.FromEdges(monitorBounds.Right - widthPx, monitorBounds.Top, monitorBounds.Right, monitorBounds.Bottom);
        }

        _lastMonitor = monitorBounds;
        _lastWidthPx = widthPx;

        _updating = true;
        try
        {
            EnsureRegistered();

            var data = new APPBARDATA
            {
                cbSize = Marshal.SizeOf<APPBARDATA>(),
                hWnd = _windowHandle,
                uCallbackMessage = CallbackMessage,
                uEdge = ABE_RIGHT,
                rc = RECT.FromEdges(
                    monitorBounds.Right - widthPx,
                    monitorBounds.Top,
                    monitorBounds.Right,
                    monitorBounds.Bottom),
            };

            // Let the shell keep us clear of taskbars and other appbars.
            SHAppBarMessage(ABM_QUERYPOS, ref data);

            // ABM_QUERYPOS may move the edge (for example when a taskbar is docked
            // on the right), so re-apply our width against the queried right edge.
            data.rc.Left = data.rc.Right - widthPx;
            SHAppBarMessage(ABM_SETPOS, ref data);

            ReservedRect = data.rc;
            return data.rc;
        }
        finally
        {
            _updating = false;
        }
    }

    /// <summary>Re-queries the reserved rectangle after an ABN_POSCHANGED notification.</summary>
    public RECT? Refresh()
    {
        if (_disposed || !_registered || _lastMonitor is not { } monitor || _lastWidthPx <= 0)
        {
            return ReservedRect;
        }

        return Reserve(monitor, _lastWidthPx);
    }

    /// <summary>Handles the registered appbar callback message in a window procedure.</summary>
    public bool HandleWindowMessage(int message, IntPtr wParam)
    {
        if (message != CallbackMessage)
        {
            return false;
        }

        if (!_disposed && (int)wParam == ABN_POSCHANGED && !_updating)
        {
            PositionChanged?.Invoke();
        }

        return true;
    }

    private void EnsureRegistered()
    {
        if (_registered)
        {
            return;
        }

        var data = new APPBARDATA
        {
            cbSize = Marshal.SizeOf<APPBARDATA>(),
            hWnd = _windowHandle,
            uCallbackMessage = CallbackMessage,
            uEdge = ABE_RIGHT,
        };

        _registered = SHAppBarMessage(ABM_NEW, ref data) != 0;
        if (!_registered)
        {
            throw new InvalidOperationException("Windows refused to register the SideHos appbar.");
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_registered)
        {
            var data = new APPBARDATA
            {
                cbSize = Marshal.SizeOf<APPBARDATA>(),
                hWnd = _windowHandle,
            };
            SHAppBarMessage(ABM_REMOVE, ref data);
            _registered = false;
        }

        ReservedRect = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct APPBARDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public RECT rc;
        public IntPtr lParam;
    }

    [DllImport("shell32.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern uint SHAppBarMessage(uint dwMessage, ref APPBARDATA pData);
}
