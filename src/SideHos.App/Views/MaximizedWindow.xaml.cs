using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using SideHos.App.Services;
using SideHos.App.ViewModels;
using WinFormsVideoView = LibVLCSharp.WinForms.VideoView;

namespace SideHos.App.Views;

/// <summary>
/// Borderless player that fills the desktop area next to the side panel. It
/// plays its own copy of the selected stream at the highest available quality
/// and reuses the same window when the user picks another sidebar video.
/// </summary>
public partial class MaximizedWindow : Window
{
    private readonly MainWindow _mainWindow;
    private VideoItemViewModel? _video;
    private WinFormsVideoView? _videoView;
    private Window? _chromeWindow;
    private MaximizedOverlay? _chrome;
    private IntPtr _hwnd;
    private IntPtr _chromeHwnd;
    private RECT _area;

    public MaximizedWindow(MainWindow mainWindow)
    {
        _mainWindow = mainWindow;
        InitializeComponent();
        Owner = mainWindow;
        SourceInitialized += OnSourceInitialized;
    }

    /// <summary>True while this window holds a live player for the selected card.</summary>
    public bool HasVideo => _video is not null;

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        UpdateBounds();
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateBounds();
        EnsureChromeWindow();
        UpdateCropGeometry();
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateCropGeometry();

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

        _area = area;
        NativeMethods.SetWindowPos(
            _hwnd,
            IntPtr.Zero,
            area.Left,
            area.Top,
            area.Width,
            area.Height,
            NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
        PositionChrome();
    }

    /// <summary>Switches the maximized frame to a new highest-quality player instance.</summary>
    public void ShowVideo(VideoItemViewModel video)
    {
        DetachVideo();
        _video = video;
        DataContext = video;
        if (_chrome is not null)
        {
            _chrome.DataContext = video;
        }

        try
        {
            var videoView = new WinFormsVideoView
            {
                Dock = System.Windows.Forms.DockStyle.Fill,
                BackColor = System.Drawing.Color.Black,
                MediaPlayer = video.MediaPlayer,
            };

            _videoView = videoView;
            VideoHost.Child = videoView;
            video.PropertyChanged += OnVideoPropertyChanged;
            UpdateCropGeometry();
            video.AttachView();
        }
        catch
        {
            // The error overlay shows the player error if the surface cannot be attached.
        }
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

    private void EnsureChromeWindow()
    {
        if (_chromeWindow is not null)
        {
            return;
        }

        var overlay = new MaximizedOverlay { DataContext = _video };
        overlay.CloseRequested += OnChromeCloseRequested;

        var window = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false,
            Focusable = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Owner = this,
            Content = overlay,
        };
        window.SourceInitialized += OnChromeSourceInitialized;
        window.KeyDown += OnChromeKeyDown;

        _chrome = overlay;
        _chromeWindow = window;
        window.Show();
    }

    private void OnChromeSourceInitialized(object? sender, EventArgs e)
    {
        if (_chromeWindow is not null)
        {
            _chromeHwnd = new WindowInteropHelper(_chromeWindow).Handle;
        }

        PositionChrome();
    }

    private void PositionChrome()
    {
        if (_chromeHwnd == IntPtr.Zero || _area.IsEmpty)
        {
            return;
        }

        NativeMethods.SetWindowPos(
            _chromeHwnd,
            IntPtr.Zero,
            _area.Left,
            _area.Top,
            _area.Width,
            _area.Height,
            NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }

    private void OnChromeCloseRequested(object? sender, EventArgs e) => Close();

    private void OnChromeKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    private void DetachVideo()
    {
        var video = _video;
        var videoView = _videoView;
        _video = null;
        _videoView = null;

        if (video is not null)
        {
            video.PropertyChanged -= OnVideoPropertyChanged;
        }

        if (videoView is not null)
        {
            try
            {
                VideoHost.Child = null;
            }
            catch
            {
                // Best effort while switching videos.
            }

            try
            {
                videoView.Dispose();
            }
            catch
            {
                // Best effort while switching videos.
            }
        }

        DataContext = null;
        if (_chrome is not null)
        {
            _chrome.DataContext = null;
        }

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

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        SourceInitialized -= OnSourceInitialized;
        CloseChromeWindow();
        DetachVideo();
    }

    private void CloseChromeWindow()
    {
        var window = _chromeWindow;
        var overlay = _chrome;
        _chromeWindow = null;
        _chrome = null;
        _chromeHwnd = IntPtr.Zero;

        if (overlay is not null)
        {
            overlay.CloseRequested -= OnChromeCloseRequested;
            overlay.DataContext = null;
        }

        if (window is null)
        {
            return;
        }

        window.SourceInitialized -= OnChromeSourceInitialized;
        window.KeyDown -= OnChromeKeyDown;
        try
        {
            window.Content = null;
            window.Close();
        }
        catch
        {
            // The owned window may already be closing with its owner.
        }
    }
}
