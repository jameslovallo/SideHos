using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SideHos.App.Models;
using SideHos.App.Services;
using SideHos.App.ViewModels;
using SideHos.App.Views;

namespace SideHos.App;

/// <summary>
/// The locked side panel. It reserves a true Windows appbar on the right edge
/// of the selected display. Closing or minimizing hides it to the notification
/// area (ShowMo-style) while favorites keep polling and recording; restoring
/// re-reserves the edge and focuses the panel.
/// </summary>
public partial class MainWindow : Window
{
    private const int WmDisplayChange = 0x007E;
    private const int WmDpiChanged = 0x02E0;

    private readonly MainViewModel _viewModel;
    private AppBarService? _appBar;
    private TrayIconService? _tray;
    private HwndSource? _source;
    private IntPtr _hwnd;
    private RECT _lockedRect;
    private bool _hasLockedRect;
    private bool _isClosing;
    private bool _isExiting;
    private bool _isHiddenToTray;
    private bool _appBarFailureShown;
    private bool _displaysRefreshPending;
    private MaximizedWindow? _maximizedWindow;
    private VideoItemViewModel? _maximizedSource;

    public MainWindow(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();

        DataContext = viewModel;
        viewModel.LayoutChanged += OnLayoutChanged;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.MaximizeRequested += OnMaximizeRequested;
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

        _tray = new TrayIconService();
        _tray.OpenRequested += OnTrayOpenRequested;
        _tray.CloseRequested += OnTrayCloseRequested;
        _tray.UpdateRecordingCount(_viewModel.ActiveRecordings);
        _tray.Show();
        UpdateWindowIcon(_viewModel.ActiveRecordings);

        _ = _viewModel.StartBridgeAsync();
        _ = _viewModel.StartFavoritesAsync();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.ActiveRecordings))
        {
            return;
        }

        var active = _viewModel.ActiveRecordings;
        _tray?.UpdateRecordingCount(active);
        UpdateWindowIcon(active);
    }

    private void UpdateWindowIcon(int activeRecordings)
    {
        var path = TrayIconService.ResolveRecordingIconPath(activeRecordings);
        if (path is null)
        {
            return;
        }

        try
        {
            Icon = BitmapFrame.Create(new Uri(path), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        }
        catch
        {
            // Keep the previous icon if the asset cannot be loaded.
        }
    }

    private void OnTrayOpenRequested()
        => Dispatcher.BeginInvoke(new Action(RestoreFromTray));

    private void OnTrayCloseRequested()
        => Dispatcher.BeginInvoke(new Action(ExitApplication));

    /// <summary>Restores the panel from the tray, re-reserves the appbar, and focuses it.</summary>
    public void RestoreFromTray()
    {
        if (_isExiting || _hwnd == IntPtr.Zero)
        {
            return;
        }

        _isHiddenToTray = false;
        if (WindowState != WindowState.Normal)
        {
            WindowState = WindowState.Normal;
        }

        NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_SHOW);
        NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_RESTORE);

        if (_appBar is null)
        {
            _appBar = new AppBarService(_hwnd);
            _appBar.PositionChanged += OnAppBarPositionChanged;
        }

        ApplyLayout();
        Activate();
        NativeMethods.SetForegroundWindow(_hwnd);
        _viewModel.ResumePlaybackFromTray();
    }

    private void HideToTray()
    {
        if (_isExiting || _hwnd == IntPtr.Zero)
        {
            return;
        }

        _isHiddenToTray = true;
        _maximizedWindow?.Close();
        _viewModel.PausePlaybackForTray();

        // Release the reserved desktop strip while the panel is hidden so
        // other windows can use the space. It is re-reserved on restore.
        if (_appBar is not null)
        {
            _appBar.PositionChanged -= OnAppBarPositionChanged;
            try
            {
                _appBar.Dispose();
            }
            catch
            {
                // Best effort.
            }

            _appBar = null;
        }

        NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_HIDE);
    }

    private void ExitApplication()
    {
        if (_isExiting)
        {
            return;
        }

        _isExiting = true;
        Close();
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);

        if (_isClosing || _isHiddenToTray || !_hasLockedRect || _hwnd == IntPtr.Zero)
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
        if (_isClosing || _isHiddenToTray || _hwnd == IntPtr.Zero)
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
        if (_hwnd == IntPtr.Zero || _isClosing || _isHiddenToTray)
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

        _maximizedWindow?.UpdateBounds();

        if (Opacity < 1)
        {
            Opacity = 1;
        }
    }

    /// <summary>Returns the work area next to the side panel, in physical pixels.</summary>
    public RECT GetMaximizedAreaPixels()
    {
        var display = ResolveDisplay();
        var screen = System.Windows.Forms.Screen.AllScreens.FirstOrDefault(candidate => candidate.DeviceName == display.Id)
            ?? System.Windows.Forms.Screen.PrimaryScreen;
        if (screen is null)
        {
            return default;
        }

        var work = screen.WorkingArea;
        var scale = display.Scale > 0 ? display.Scale : 1.0;
        var panelLeft = _hasLockedRect
            ? _lockedRect.Left
            : work.Right - (int)Math.Round(_viewModel.PanelWidth * scale);
        var left = work.Left;
        var right = Math.Clamp(panelLeft, left + 1, work.Right);
        return RECT.FromEdges(left, work.Top, right, work.Bottom);
    }

    private void OnMaximizeRequested(VideoItemViewModel source) => ShowMaximized(source);

    /// <summary>Opens or reuses the borderless maximized player for the selected sidebar video.</summary>
    public void ShowMaximized(VideoItemViewModel source)
    {
        if (_isExiting || _isClosing || _isHiddenToTray || _hwnd == IntPtr.Zero)
        {
            return;
        }

        if (_maximizedWindow is null)
        {
            var window = new MaximizedWindow(this);
            window.Closed += OnMaximizedClosed;
            _maximizedWindow = window;
            window.Show();
        }

        if (ReferenceEquals(_maximizedSource, source) && _maximizedWindow.HasVideo)
        {
            _maximizedWindow.UpdateBounds();
            _maximizedWindow.Activate();
            return;
        }

        if (!ReferenceEquals(_maximizedSource, source))
        {
            _maximizedSource?.ResumeFromMaximized();
            _maximizedSource = source;
            source.PauseForMaximized();
        }

        _maximizedWindow.ShowVideo(_viewModel.CreateMaximizedVideo(source));
        _maximizedWindow.UpdateBounds();
        _maximizedWindow.Activate();
    }

    private void OnMaximizedClosed(object? sender, EventArgs e)
    {
        _maximizedWindow = null;
        _maximizedSource?.ResumeFromMaximized();
        _maximizedSource = null;
    }

    private void CloseMaximizedWindow()
    {
        var window = _maximizedWindow;
        _maximizedWindow = null;
        if (window is not null)
        {
            window.Closed -= OnMaximizedClosed;
            try
            {
                window.Close();
            }
            catch
            {
                // Best effort during shutdown.
            }
        }

        _maximizedSource?.ResumeFromMaximized();
        _maximizedSource = null;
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
                if (!_isClosing && !_isHiddenToTray && _hasLockedRect)
                {
                    var pos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
                    pos.x = _lockedRect.Left;
                    pos.y = _lockedRect.Top;
                    pos.cx = _lockedRect.Width;
                    pos.cy = _lockedRect.Height;
                    // Never let the shell cancel our show transitions.
                    pos.flags &= ~NativeMethods.SWP_HIDEWINDOW;
                    Marshal.StructureToPtr(pos, lParam, fDeleteOld: false);
                }
                break;

            case NativeMethods.WM_SYSCOMMAND:
                var command = (int)wParam & 0xFFF0;
                if (command == NativeMethods.SC_MINIMIZE)
                {
                    handled = true;
                    Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(HideToTray));
                    return IntPtr.Zero;
                }

                if (command is NativeMethods.SC_MOVE or NativeMethods.SC_SIZE or NativeMethods.SC_MAXIMIZE)
                {
                    handled = true;
                    return IntPtr.Zero;
                }
                break;

            case NativeMethods.WM_SETTINGCHANGE:
            case NativeMethods.WM_THEMECHANGED:
                _tray?.RefreshTheme();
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
        if (!_isExiting && !Environment.HasShutdownStarted)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        _isExiting = true;
        _isClosing = true;

        _viewModel.LayoutChanged -= OnLayoutChanged;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.MaximizeRequested -= OnMaximizeRequested;
        CloseMaximizedWindow();

        if (_tray is not null)
        {
            _tray.OpenRequested -= OnTrayOpenRequested;
            _tray.CloseRequested -= OnTrayCloseRequested;
            _tray.Dispose();
            _tray = null;
        }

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
        // disposes the view model (players, proxy, recorder and loopback bridge).
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _viewModel.IsSidebarOpen)
        {
            _viewModel.CloseSidebarCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void SidebarPanel_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (SidebarPanel.IsVisible)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                SidebarPanel.Focus();
            }));
        }
    }
}
