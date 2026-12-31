using System.ComponentModel;
using Windows.ApplicationModel.DataTransfer;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using LibVLCSharp.Platforms.Windows;
using SideHos.App.Services;
using SideHos.App.ViewModels;
using Windows.Graphics;
using WinRT.Interop;

namespace SideHos.App.Views;

/// <summary>
/// Borderless WinUI 3 player that fills the desktop area next to the side panel.
/// It plays its own copy of the selected stream at the highest available quality
/// and reuses the same window and VideoView when the selection changes.
/// </summary>
public partial class MaximizedWindow : Window
{
    private readonly MainWindow _mainWindow;
    private readonly IntPtr _hwnd;
    private VideoItemViewModel? _video;
    private string[]? _swapChainOptions;
    private bool _videoViewReady;

    public MaximizedWindow(MainWindow mainWindow)
    {
        _mainWindow = mainWindow;
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);

        if (mainWindow.WindowHandle != IntPtr.Zero)
        {
            NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWLP_HWNDPARENT, mainWindow.WindowHandle);
        }

        AppWindow.Title = "SideHos";
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = true;
        }
        NativeMethods.RemoveWindowFrame(_hwnd);

        Closed += Window_Closed;

        // Accept links dropped anywhere on the maximized player too.
        Root.AddHandler(UIElement.DragOverEvent, new DragEventHandler(Root_DragOver), true);
        Root.AddHandler(UIElement.DropEvent, new DragEventHandler(Root_Drop), true);
    }

    /// <summary>True while this window holds a live player for the selected card.</summary>
    public bool HasVideo => _video is not null;

    private void Root_Loaded(object sender, RoutedEventArgs e)
    {
        NativeMethods.HideFromTaskbar(_hwnd);
        UpdateBounds();
        UpdateCropGeometry();
    }

    private void Root_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateCropGeometry();

    /// <summary>Locks this window to the work area next to the side panel, in physical pixels.</summary>
    public void UpdateBounds()
    {
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        var area = _mainWindow.GetMaximizedAreaPixels();
        if (area.IsEmpty)
        {
            return;
        }

        try
        {
            AppWindow.MoveAndResize(new RectInt32(area.Left, area.Top, area.Width, area.Height));
        }
        catch
        {
            // Keep the current bounds if the presenter rejects the move.
        }

        EnsureOnTop();
    }

    /// <summary>
    /// Puts the player at the top of the topmost band so it stays above
    /// borderless fullscreen game windows.
    /// </summary>
    public void EnsureOnTop()
    {
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        NativeMethods.SetWindowPos(
            _hwnd,
            NativeMethods.HWND_TOPMOST,
            0,
            0,
            0,
            0,
            NativeMethods.SWP_NOMOVE |
            NativeMethods.SWP_NOSIZE |
            NativeMethods.SWP_NOACTIVATE |
            NativeMethods.SWP_NOOWNERZORDER);
    }

    /// <summary>Switches the maximized frame to a new highest-quality player instance.</summary>
    public void ShowVideo(VideoItemViewModel video)
    {
        DetachVideo();
        _video = video;
        Root.DataContext = video;
        video.PropertyChanged += OnVideoPropertyChanged;
        AttachToViewModel();
    }

    private void VideoView_Initialized(object? sender, InitializedEventArgs e)
    {
        _swapChainOptions = e.SwapChainOptions;
        _videoViewReady = true;
        AttachToViewModel();
    }

    private void AttachToViewModel()
    {
        if (_video is null || !_videoViewReady || _swapChainOptions is null)
        {
            return;
        }

        _video.AttachView(_swapChainOptions);
        try
        {
            VideoView.MediaPlayer = _video.MediaPlayer;
        }
        catch
        {
            // The error overlay shows the player error if the view cannot attach.
        }

        UpdateCropGeometry();
    }

    private void OnVideoPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(VideoItemViewModel.IsPlaying) or nameof(VideoItemViewModel.HasError))
        {
            UpdateCropGeometry();
        }
    }

    private void UpdateCropGeometry()
    {
        if (_video is null || Root.ActualWidth <= 0 || Root.ActualHeight <= 0)
        {
            return;
        }

        // Cropping the source to the frame's aspect ratio fills the window (object-cover).
        _video.SetCropGeometry(Root.ActualWidth, Root.ActualHeight);
    }

    private void DetachVideo()
    {
        var video = _video;
        var videoView = VideoView;
        _video = null;

        if (video is not null)
        {
            video.PropertyChanged -= OnVideoPropertyChanged;
        }

        try
        {
            videoView.MediaPlayer = null;
        }
        catch
        {
            // Best effort while switching videos.
        }

        Root.DataContext = null;

        if (video is not null)
        {
            try
            {
                video.Dispose();
            }
            catch
            {
                // Best effort while switching videos.
            }
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void Root_DragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = MainWindow.CanAcceptDroppedLink(e.DataView)
            ? DataPackageOperation.Copy
            : DataPackageOperation.None;
        e.Handled = true;
    }

    private async void Root_Drop(object sender, DragEventArgs e)
    {
        if (!MainWindow.CanAcceptDroppedLink(e.DataView))
        {
            return;
        }

        e.Handled = true;
        var link = await MainWindow.ReadDroppedLinkAsync(e.DataView);
        if (link is not null)
        {
            await _mainWindow.AddDroppedLinkAsync(link);
        }
    }

    private void EscapeAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        Close();
        args.Handled = true;
    }

    private void Window_Closed(object sender, WindowEventArgs args)
    {
        Closed -= Window_Closed;
        DetachVideo();
        _swapChainOptions = null;
        _videoViewReady = false;
    }
}
