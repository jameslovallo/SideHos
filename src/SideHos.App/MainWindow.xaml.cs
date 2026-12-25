using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using SideHos.App.Models;
using SideHos.App.Services;
using SideHos.App.ViewModels;

namespace SideHos.App;

/// <summary>
/// The locked side panel. It reserves a true Windows appbar on the right edge
/// of the selected display and intercepts every attempt to move, resize,
/// minimize or hide the window.
/// </summary>
public partial class MainWindow : Window
{
    private const int WmDisplayChange = 0x007E;
    private const int WmDpiChanged = 0x02E0;

    private readonly MainViewModel _viewModel;
    private AppBarService? _appBar;
    private HwndSource? _source;
    private IntPtr _hwnd;
    private RECT _lockedRect;
    private bool _hasLockedRect;
    private bool _isClosing;
    private bool _appBarFailureShown;
    private bool _displaysRefreshPending;

    public MainWindow(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();

        DataContext = viewModel;
        viewModel.LayoutChanged += OnLayoutChanged;
        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);

        TryEnableDarkTitleBar();
        _appBar = new AppBarService(_hwnd);
        _appBar.PositionChanged += OnAppBarPositionChanged;

        ApplyLayout();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Apply once more after the first layout pass so the reserved rect is
        // exactly what the shell accepted.
        ApplyLayout();
        _ = _viewModel.StartBridgeAsync();
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);

        if (_isClosing || !_hasLockedRect || _hwnd == IntPtr.Zero)
        {
            return;
        }

        // The shell can minimize a window without sending WM_SYSCOMMAND
        // (Show desktop, ShowWindow from another process, taskbar commands).
        // Snap back on the next dispatcher turn so the panel never disappears.
        if (WindowState != WindowState.Normal)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(RestoreLockedWindow));
        }
    }

    private void RestoreLockedWindow()
    {
        if (_isClosing || _hwnd == IntPtr.Zero)
        {
            return;
        }

        if (WindowState != WindowState.Normal)
        {
            WindowState = WindowState.Normal;
        }

        // SW_SHOWNOACTIVATE brings a hidden or minimized HWND back without
        // stealing focus from the app the user is working in.
        NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_SHOWNOACTIVATE);
        ApplyLayout();
    }

    private void OnLayoutChanged() => ApplyLayout();

    private void OnAppBarPositionChanged()
    {
        // The shell can move our strip when a taskbar moves or another appbar
        // appears. Re-query and re-lock on the next dispatcher turn.
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(ApplyLayout));
    }

    private void ApplyLayout()
    {
        if (_hwnd == IntPtr.Zero || _isClosing)
        {
            return;
        }

        var display = ResolveDisplay();
        var scale = display.Scale > 0 ? display.Scale : 1.0;
        var widthPx = (int)Math.Round(_viewModel.PanelWidth * scale);
        widthPx = Math.Clamp(widthPx, 1, Math.Max(1, display.WidthPixels - 1));

        var monitor = RECT.FromEdges(
            display.X,
            display.Y,
            display.X + display.WidthPixels,
            display.Y + display.HeightPixels);

        var rect = RECT.FromEdges(
            monitor.Right - widthPx,
            monitor.Top,
            monitor.Right,
            monitor.Bottom);

        if (_appBar is { } appBar)
        {
            try
            {
                rect = appBar.Reserve(monitor, widthPx);
            }
            catch (Exception ex)
            {
                TryReportAppBarFailure(ex);
            }
        }

        // WPF sizes the visual tree in DIPs; keep both worlds in sync so the
        // XAML content fills the physical reservation at any DPI scale.
        Width = Math.Max(1, rect.Width / scale);
        Height = Math.Max(1, rect.Height / scale);

        _lockedRect = rect;
        _hasLockedRect = true;

        NativeMethods.SetWindowPos(
            _hwnd,
            IntPtr.Zero,
            rect.Left,
            rect.Top,
            rect.Width,
            rect.Height,
            NativeMethods.SWP_NOZORDER |
            NativeMethods.SWP_NOACTIVATE |
            NativeMethods.SWP_NOOWNERZORDER |
            NativeMethods.SWP_NOSENDCHANGING);

        if (Opacity < 1)
        {
            Opacity = 1;
        }
    }

    private DisplayOption ResolveDisplay()
    {
        var displays = _viewModel.Displays;
        var selected = _viewModel.SelectedDisplay;

        foreach (var display in displays)
        {
            if (display.Id == selected.Id)
            {
                return display;
            }
        }

        foreach (var display in displays)
        {
            if (display.IsPrimary)
            {
                return display;
            }
        }

        return selected;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_appBar is not null && _appBar.HandleWindowMessage(msg, wParam))
        {
            handled = true;
            return IntPtr.Zero;
        }

        switch (msg)
        {
            case NativeMethods.WM_WINDOWPOSCHANGING:
                if (!_isClosing && _hasLockedRect)
                {
                    var pos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
                    pos.x = _lockedRect.Left;
                    pos.y = _lockedRect.Top;
                    pos.cx = _lockedRect.Width;
                    pos.cy = _lockedRect.Height;
                    // Never let the shell cancel our show/hide transitions.
                    pos.flags &= ~NativeMethods.SWP_HIDEWINDOW;
                    Marshal.StructureToPtr(pos, lParam, fDeleteOld: false);
                }
                break;

            case NativeMethods.WM_SYSCOMMAND:
                var command = (int)wParam & 0xFFF0;
                if (command is NativeMethods.SC_MOVE or NativeMethods.SC_SIZE
                    or NativeMethods.SC_MINIMIZE or NativeMethods.SC_MAXIMIZE)
                {
                    handled = true;
                    return IntPtr.Zero;
                }
                break;

            case WmDpiChanged:
            case WmDisplayChange:
                ScheduleDisplayRefresh();
                break;
        }

        return IntPtr.Zero;
    }

    private void ScheduleDisplayRefresh()
    {
        if (_displaysRefreshPending || _isClosing)
        {
            return;
        }

        _displaysRefreshPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _displaysRefreshPending = false;
            if (_isClosing)
            {
                return;
            }

            try
            {
                _viewModel.RefreshDisplays(DisplayService.GetDisplays());
            }
            catch (Exception)
            {
                // Keep the current layout if monitor enumeration fails mid-session.
            }

            ApplyLayout();
        }));
    }

    private void TryEnableDarkTitleBar()
    {
        try
        {
            var enabled = 1;
            NativeMethods.DwmSetWindowAttribute(
                _hwnd,
                NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE,
                ref enabled,
                sizeof(int));
        }
        catch (Exception)
        {
            // Older Windows builds do not support the attribute; purely cosmetic.
        }
    }

    private void TryReportAppBarFailure(Exception ex)
    {
        if (_appBarFailureShown)
        {
            return;
        }

        _appBarFailureShown = true;
        MessageBox.Show(
            $"Windows did not accept the side-panel reservation, so other windows will not shrink around SideHos.\n\n{ex.Message}",
            "SideHos",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        _isClosing = true;

        _viewModel.LayoutChanged -= OnLayoutChanged;

        if (_appBar is not null)
        {
            _appBar.PositionChanged -= OnAppBarPositionChanged;
            try
            {
                // ABM_REMOVE releases the reserved work area immediately.
                _appBar.Dispose();
            }
            catch (Exception)
            {
                // Best-effort release during shutdown.
            }
            _appBar = null;
        }

        _source?.RemoveHook(WndProc);
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        // With ShutdownMode=OnMainWindowClose, WPF calls OnExit next, which
        // disposes the view model (players, proxy and loopback bridge).
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_viewModel.IsSettingsOpen)
            {
                _viewModel.CloseSettingsCommand.Execute(null);
                e.Handled = true;
            }
            else if (_viewModel.IsAddPanelOpen)
            {
                _viewModel.CloseAddPanelCommand.Execute(null);
                e.Handled = true;
            }
        }
    }

    private void AddUrlTextBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (AddUrlTextBox.IsVisible)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                AddUrlTextBox.Focus();
                Keyboard.Focus(AddUrlTextBox);
            }));
        }
    }

    private void SettingsPanel_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (SettingsPanel.IsVisible)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                SettingsPanel.Focus();
                SettingsCloseButton.Focus();
            }));
        }
    }
}
