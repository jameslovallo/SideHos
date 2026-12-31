using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Windows.ApplicationModel.DataTransfer;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using SideHos.App.Models;
using SideHos.App.Services;
using SideHos.App.ViewModels;
using SideHos.App.Views;
using VirtualKey = Windows.System.VirtualKey;
using WinRT.Interop;

namespace SideHos.App;

/// <summary>
/// The locked WinUI 3 side panel. It reserves a true Windows appbar on the right
/// edge of the selected display. Closing or minimizing hides it to the
/// notification area while favorites and recordings keep running.
/// </summary>
public partial class MainWindow : Window
{
    private const int WmDisplayChange = 0x007E;
    private const int WmDpiChanged = 0x02E0;

    private readonly MainViewModel _viewModel;
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly NativeMethods.SubclassProc _subclassProc;
    private readonly GameWindowFitService _gameWindowFit;
    private AppBarService? _appBar;
    private TrayIconService? _tray;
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
    private VirtualDesktopWindow? _virtualDesktopWindow;
    private bool _gameWindowDialogOpen;
    private Storyboard? _sidebarStoryboard;

    public MainWindow(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();

        _dispatcherQueue = DispatcherQueue.GetForCurrentThread()
            ?? throw new InvalidOperationException("SideHos must create its window on the UI thread.");
        Root.DataContext = viewModel;
        _hwnd = WindowNative.GetWindowHandle(this);

        viewModel.LayoutChanged += OnLayoutChanged;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.MaximizeRequested += OnMaximizeRequested;
        viewModel.PickFolderAsync = PickFolderAsync;
        _gameWindowFit = new GameWindowFitService();
        _gameWindowFit.Ended += OnGameWindowFitEnded;

        AppWindow.Title = "SideHos";
        SystemBackdrop = new MicaBackdrop();
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = true;
            presenter.IsAlwaysOnTop = true;
        }
        NativeMethods.RemoveWindowFrame(_hwnd);

        AppWindow.Closing += OnAppWindowClosing;
        Closed += Window_Closed;
        _subclassProc = WndProc;
        NativeMethods.SetWindowSubclass(_hwnd, _subclassProc, (UIntPtr)1, IntPtr.Zero);

        // Accept links dropped anywhere on the panel, including over controls.
        Root.AddHandler(UIElement.DragOverEvent, new DragEventHandler(Root_DragOver), true);
        Root.AddHandler(UIElement.DropEvent, new DragEventHandler(Root_Drop), true);

        ApplyLayout();
    }

    /// <summary>The top-level window handle, used to own the maximized window.</summary>
    public IntPtr WindowHandle => _hwnd;

    private void Root_Loaded(object sender, RoutedEventArgs e)
    {
        if (_appBar is null)
        {
            _appBar = new AppBarService(_hwnd);
            _appBar.PositionChanged += OnAppBarPositionChanged;
        }

        // Re-apply after the first show in case WinUI restored default frame styles.
        NativeMethods.RemoveWindowFrame(_hwnd);
        ApplyLayout();

        _tray = new TrayIconService(_hwnd);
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
        if (e.PropertyName == nameof(MainViewModel.ActiveRecordings))
        {
            var active = _viewModel.ActiveRecordings;
            _tray?.UpdateRecordingCount(active);
            UpdateWindowIcon(active);
            return;
        }

        if (e.PropertyName == nameof(MainViewModel.IsSidebarOpen))
        {
            UpdateSidebarView();
        }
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
            AppWindow.SetIcon(path);
        }
        catch
        {
            // Keep the previous icon if the asset cannot be loaded.
        }
    }

    private void OnTrayOpenRequested()
        => _dispatcherQueue.TryEnqueue(RestoreFromTray);

    private void OnTrayCloseRequested()
        => _dispatcherQueue.TryEnqueue(ExitApplication);

    /// <summary>Restores the panel from the tray, re-reserves the appbar, and focuses it.</summary>
    public void RestoreFromTray()
    {
        if (_isExiting || _hwnd == IntPtr.Zero)
        {
            return;
        }

        _isHiddenToTray = false;
        NativeMethods.HideFromTaskbar(_hwnd);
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
        if (_isExiting || _isHiddenToTray || _hwnd == IntPtr.Zero)
        {
            return;
        }

        _isHiddenToTray = true;
        _maximizedWindow?.Close();
        CloseVirtualDesktopWindow();
        StopFittingGameWindow();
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
        _isClosing = true;
        Close();
    }

    /// <summary>Closes the window for an app exit or an unhandled error.</summary>
    public void CloseForExit()
    {
        _isExiting = true;
        _isClosing = true;
        try
        {
            Close();
        }
        catch
        {
            // Best effort while shutting down.
        }
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_isExiting || Environment.HasShutdownStarted)
        {
            return;
        }

        args.Cancel = true;
        _dispatcherQueue.TryEnqueue(HideToTray);
    }

    private void RestoreLockedWindow()
    {
        if (_isClosing || _isHiddenToTray || _hwnd == IntPtr.Zero)
        {
            return;
        }

        NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_SHOWNOACTIVATE);
        ApplyLayout();
    }

    private void OnLayoutChanged() => ApplyLayout();

    private void OnAppBarPositionChanged()
    {
        _dispatcherQueue.TryEnqueue(ApplyLayout);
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
        _virtualDesktopWindow?.UpdateBounds();
        _gameWindowFit.UpdateBounds(GetMaximizedAreaPixels());
    }

    /// <summary>Returns the work area next to the side panel, in physical pixels.</summary>
    public RECT GetMaximizedAreaPixels()
    {
        var display = ResolveDisplay();
        var scale = display.Scale > 0 ? display.Scale : 1.0;
        var left = display.X;
        var top = display.Y;
        var right = display.X + display.WidthPixels;
        var bottom = display.Y + display.HeightPixels;

        var center = new POINT
        {
            X = display.X + display.WidthPixels / 2,
            Y = display.Y + display.HeightPixels / 2,
        };
        var monitor = NativeMethods.MonitorFromPoint(center, NativeMethods.MONITOR_DEFAULTTONEAREST);
        if (monitor != IntPtr.Zero)
        {
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (NativeMethods.GetMonitorInfo(monitor, ref info))
            {
                left = info.rcWork.Left;
                top = info.rcWork.Top;
                right = info.rcWork.Right;
                bottom = info.rcWork.Bottom;
            }
        }

        var panelLeft = _hasLockedRect
            ? _lockedRect.Left
            : right - (int)Math.Round(_viewModel.PanelWidth * scale);
        var clampedRight = Math.Clamp(panelLeft, left + 1, right);
        return RECT.FromEdges(left, top, clampedRight, bottom);
    }

    private void OnMaximizeRequested(VideoItemViewModel source) => ShowMaximized(source);

    /// <summary>Opens, switches, or closes the borderless maximized player.</summary>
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
            window.Activate();
        }

        if (ReferenceEquals(_maximizedSource, source) && _maximizedWindow.HasVideo)
        {
            // Clicking the stream that is already in the large player closes it.
            CloseMaximizedWindow();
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

    /// <summary>Opens or closes the temporary borderless virtual desktop window.</summary>
    private void ToggleVirtualDesktop()
    {
        if (_isExiting || _isClosing || _isHiddenToTray || _hwnd == IntPtr.Zero)
        {
            return;
        }

        if (_virtualDesktopWindow is not null)
        {
            CloseVirtualDesktopWindow();
            return;
        }

        var window = new VirtualDesktopWindow(this);
        window.Closed += OnVirtualDesktopClosed;
        _virtualDesktopWindow = window;
        window.Activate();
        window.UpdateBounds();
        UpdateVirtualDesktopToolTip();
    }

    private void OnVirtualDesktopClosed(object sender, WindowEventArgs args)
    {
        _virtualDesktopWindow = null;
        UpdateVirtualDesktopToolTip();
    }

    private void CloseVirtualDesktopWindow()
    {
        var window = _virtualDesktopWindow;
        _virtualDesktopWindow = null;
        if (window is not null)
        {
            window.Closed -= OnVirtualDesktopClosed;
            try
            {
                window.Close();
            }
            catch
            {
                // Best effort during shutdown.
            }
        }

        UpdateVirtualDesktopToolTip();
    }

    private void UpdateVirtualDesktopToolTip()
    {
        ToolTipService.SetToolTip(
            VirtualDesktopButton,
            _virtualDesktopWindow is null ? "Create virtual desktop" : "Close virtual desktop");
    }

    private void VirtualDesktopButton_Click(object sender, RoutedEventArgs e) => ToggleVirtualDesktop();

    private async void GameWindowButton_Click(object sender, RoutedEventArgs e) => await ToggleGameWindowFitAsync();

    /// <summary>Starts fitting a chosen game window, or stops the current fit.</summary>
    private async Task ToggleGameWindowFitAsync()
    {
        if (_isExiting || _isClosing || _isHiddenToTray || _hwnd == IntPtr.Zero)
        {
            return;
        }

        if (_gameWindowFit.IsFitted)
        {
            StopFittingGameWindow();
            return;
        }

        if (_gameWindowDialogOpen)
        {
            return;
        }

        _gameWindowDialogOpen = true;
        try
        {
            var windows = GameWindowFitService.GetOpenWindows(_hwnd);
            if (windows.Count == 0)
            {
                await ShowMessageAsync(
                    "No game windows found",
                    "Start a game in windowed or borderless mode, keep it open, then try again.");
                return;
            }

            var list = new ListView
            {
                ItemsSource = windows,
                SelectionMode = ListViewSelectionMode.Single,
                MaxHeight = 360,
            };
            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                Title = "Fit a game window",
                Content = list,
                PrimaryButtonText = "Fit window",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                IsPrimaryButtonEnabled = false,
            };
            list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedItem is not null;

            var result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary || list.SelectedItem is not GameWindowInfo option)
            {
                return;
            }

            if (!_gameWindowFit.Fit(option.Handle, GetMaximizedAreaPixels()))
            {
                await ShowMessageAsync(
                    "Could not fit that window",
                    "SideHos could not resize that window. It may be in exclusive fullscreen, running as administrator, or already closing.");
                return;
            }

            UpdateGameWindowToolTip();
        }
        finally
        {
            _gameWindowDialogOpen = false;
        }
    }

    private void OnGameWindowFitEnded()
    {
        _dispatcherQueue.TryEnqueue(UpdateGameWindowToolTip);
    }

    private void StopFittingGameWindow()
    {
        _gameWindowFit.Restore();
        UpdateGameWindowToolTip();
    }

    private void UpdateGameWindowToolTip()
    {
        ToolTipService.SetToolTip(
            GameWindowButton,
            _gameWindowFit.IsFitted ? "Stop fitting game window" : "Fit a game window");
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = title,
            Content = message,
            CloseButtonText = "OK",
            DefaultButton = ContentDialogButton.Close,
        };
        await dialog.ShowAsync();
    }

    private void OnMaximizedClosed(object sender, WindowEventArgs args)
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

    private IntPtr WndProc(
        IntPtr hwnd,
        uint msg,
        IntPtr wParam,
        IntPtr lParam,
        IntPtr uIdSubclass,
        IntPtr dwRefData)
    {
        if (_appBar is not null && _appBar.HandleWindowMessage((int)msg, wParam))
        {
            return IntPtr.Zero;
        }

        if (msg == TrayIconService.CallbackMessage)
        {
            _tray?.HandleCallback(lParam);
            return IntPtr.Zero;
        }

        if (msg == TrayIconService.TaskbarCreatedMessage && msg != 0)
        {
            _tray?.HandleTaskbarCreated();
            return IntPtr.Zero;
        }

        switch ((int)msg)
        {
            case NativeMethods.WM_QUERYENDSESSION:
                // Tell Windows and the installer that the app is ready to close.
                return new IntPtr(1);

            case NativeMethods.WM_ENDSESSION:
                if (wParam != IntPtr.Zero)
                {
                    // The session is ending or an installer asked SideHos to close
                    // for an update. Exit cleanly so recordings and settings stop well.
                    _dispatcherQueue.TryEnqueue(DispatcherQueuePriority.High, CloseForExit);
                }

                return IntPtr.Zero;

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

            case NativeMethods.WM_SIZE:
                if ((int)wParam == NativeMethods.SIZE_MINIMIZED && !_isClosing && !_isHiddenToTray)
                {
                    _dispatcherQueue.TryEnqueue(DispatcherQueuePriority.High, RestoreLockedWindow);
                }
                break;

            case NativeMethods.WM_NCCALCSIZE:
                if (wParam != IntPtr.Zero)
                {
                    // Keep the whole window rectangle as client area so the panel
                    // fills the reserved appbar strip edge to edge.
                    return IntPtr.Zero;
                }
                break;

            case NativeMethods.WM_SYSCOMMAND:
                var command = (int)wParam & 0xFFF0;
                if (command == NativeMethods.SC_MINIMIZE)
                {
                    _dispatcherQueue.TryEnqueue(DispatcherQueuePriority.High, HideToTray);
                    return IntPtr.Zero;
                }

                if (command is NativeMethods.SC_MOVE or NativeMethods.SC_SIZE or NativeMethods.SC_MAXIMIZE)
                {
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

        return NativeMethods.DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    private void ScheduleDisplayRefresh()
    {
        if (_displaysRefreshPending || _isClosing)
        {
            return;
        }

        _displaysRefreshPending = true;
        _dispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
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
        });
    }

    private void TryReportAppBarFailure(Exception ex)
    {
        if (_appBarFailureShown)
        {
            return;
        }

        _appBarFailureShown = true;
        NativeMethods.MessageBoxW(
            _hwnd,
            $"Windows did not accept the side-panel reservation, so other windows will not shrink around SideHos.\n\n{ex.Message}",
            "SideHos",
            NativeMethods.MB_OK | NativeMethods.MB_ICONWARNING);
    }

    private async Task<string?> PickFolderAsync()
    {
        var picker = new Windows.Storage.Pickers.FolderPicker
        {
            SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.VideosLibrary,
        };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, _hwnd);
        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }

    private static readonly Regex HttpLinkRegex = new(
        @"https?://[^\s<>""']+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool CanAcceptDroppedLink(DataPackageView view)
        => view.Contains(StandardDataFormats.WebLink) || view.Contains(StandardDataFormats.Text);

    private void Root_DragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = CanAcceptDroppedLink(e.DataView)
            ? DataPackageOperation.Copy
            : DataPackageOperation.None;
        e.Handled = true;
    }

    private async void Root_Drop(object sender, DragEventArgs e)
    {
        if (!CanAcceptDroppedLink(e.DataView))
        {
            return;
        }

        e.Handled = true;
        var link = await ReadDroppedLinkAsync(e.DataView);
        if (link is not null)
        {
            await _viewModel.AddLinkAsync(link);
        }
    }

    /// <summary>Reads a web link or the first http(s) link in dropped text.</summary>
    internal static async Task<string?> ReadDroppedLinkAsync(DataPackageView view)
    {
        if (view.Contains(StandardDataFormats.WebLink))
        {
            try
            {
                var uri = await view.GetWebLinkAsync();
                if (uri is not null && IsHttpLink(uri))
                {
                    return uri.AbsoluteUri;
                }
            }
            catch
            {
                // Fall back to dropped text.
            }
        }

        if (view.Contains(StandardDataFormats.Text))
        {
            try
            {
                var text = await view.GetTextAsync();
                var match = HttpLinkRegex.Match(text ?? string.Empty);
                while (match.Success)
                {
                    var candidate = match.Value.TrimEnd('.', ',', ';', ')', ']', '}');
                    if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri) && IsHttpLink(uri))
                    {
                        return uri.AbsoluteUri;
                    }

                    match = match.NextMatch();
                }
            }
            catch
            {
                // Ignore unreadable drag data.
            }
        }

        return null;
    }

    private static bool IsHttpLink(Uri uri)
        => !string.IsNullOrEmpty(uri.Host) &&
           (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
            uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));

    internal Task AddDroppedLinkAsync(string link) => _viewModel.AddLinkAsync(link);

    private void Window_Closed(object sender, WindowEventArgs args)
    {
        _isClosing = true;
        _viewModel.LayoutChanged -= OnLayoutChanged;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.MaximizeRequested -= OnMaximizeRequested;
        _viewModel.PickFolderAsync = null;
        CloseMaximizedWindow();
        CloseVirtualDesktopWindow();
        _gameWindowFit.Ended -= OnGameWindowFitEnded;
        _gameWindowFit.Dispose();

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
                _appBar.Dispose();
            }
            catch
            {
                // Best-effort release during shutdown.
            }

            _appBar = null;
        }

        if (_hwnd != IntPtr.Zero)
        {
            AppWindow.Closing -= OnAppWindowClosing;
            NativeMethods.RemoveWindowSubclass(_hwnd, _subclassProc, (UIntPtr)1);
        }
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var command = _viewModel.IsSidebarOpen
            ? _viewModel.CloseSidebarCommand
            : _viewModel.OpenSidebarCommand;
        command.Execute(null);
    }

    /// <summary>Slides the settings view in from the right edge or back out.</summary>
    private void UpdateSidebarView()
    {
        var open = _viewModel.IsSidebarOpen;
        ToolTipService.SetToolTip(SettingsButton, open ? "Back" : "Settings");
        var distance = Root.ActualWidth > 0 ? Root.ActualWidth : 360;
        var currentX = SidebarTransform.X;
        var currentOpacity = SidebarPanel.Opacity;

        if (SidebarPanel.Visibility != Visibility.Visible)
        {
            if (!open)
            {
                return;
            }

            currentX = distance;
            currentOpacity = 0;
            SidebarTransform.X = currentX;
            SidebarPanel.Opacity = currentOpacity;
            SidebarPanel.Visibility = Visibility.Visible;
        }

        // Stop any running slide first, then start from the current offset so
        // reversing mid-animation does not jump.
        _sidebarStoryboard?.Stop();
        SidebarTransform.X = currentX;
        SidebarPanel.Opacity = currentOpacity;

        var duration = TimeSpan.FromMilliseconds(open ? 220 : 180);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var storyboard = new Storyboard();

        var slide = new DoubleAnimation
        {
            From = currentX,
            To = open ? 0 : distance,
            Duration = duration,
            EasingFunction = ease,
        };
        Storyboard.SetTarget(slide, SidebarTransform);
        Storyboard.SetTargetProperty(slide, nameof(TranslateTransform.X));

        var fade = new DoubleAnimation
        {
            From = currentOpacity,
            To = open ? 1 : 0,
            Duration = duration,
            EasingFunction = ease,
        };
        Storyboard.SetTarget(fade, SidebarPanel);
        Storyboard.SetTargetProperty(fade, nameof(UIElement.Opacity));

        storyboard.Children.Add(slide);
        storyboard.Children.Add(fade);
        storyboard.Completed += (_, _) =>
        {
            if (ReferenceEquals(_sidebarStoryboard, storyboard) && !_viewModel.IsSidebarOpen)
            {
                SidebarPanel.Visibility = Visibility.Collapsed;
                SidebarTransform.X = 0;
                SidebarPanel.Opacity = 1;
                _sidebarStoryboard = null;
            }
        };
        _sidebarStoryboard = storyboard;
        storyboard.Begin();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => HideToTray();

    private void EscapeAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (_viewModel.IsSidebarOpen)
        {
            _viewModel.CloseSidebarCommand.Execute(null);
            args.Handled = true;
        }
    }

    private void AddUrlTextBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            _viewModel.AddManualUrlCommand.Execute(null);
            e.Handled = true;
        }
    }
}
