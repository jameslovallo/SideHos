using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using SideHos.App.Services;
using SideHos.App.ViewModels;
using WinFormsVideoView = LibVLCSharp.WinForms.VideoView;

namespace SideHos.App.Views;

/// <summary>
/// Hosts the native LibVLC video surface for one <see cref="VideoItemViewModel"/>.
/// The player itself is owned by the view model so it survives recycling of the visual.
/// Hover controls live in a transparent owned window above the native video surface.
/// </summary>
public partial class VideoCard : UserControl
{
    private readonly DispatcherTimer _overlayTimer;
    private WinFormsVideoView? _videoView;
    private VideoItemViewModel? _viewModel;
    private Window? _overlayWindow;
    private PlaybackOverlay? _overlay;

    public VideoCard()
    {
        InitializeComponent();

        _overlayTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(80),
        };
        _overlayTimer.Tick += OnOverlayTimerTick;
        IsVisibleChanged += OnCardIsVisibleChanged;
        VideoFrame.SizeChanged += OnVideoFrameSizeChanged;
    }

    private void Card_Loaded(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnVideoPropertyChanged;
        }

        if (DataContext is VideoItemViewModel viewModel)
        {
            _viewModel = viewModel;
            viewModel.PropertyChanged += OnVideoPropertyChanged;
            UpdateTargetHeight(viewModel);
            AttachOverlayWindow(viewModel);
            AttachVideoView(viewModel);
        }

        _overlayTimer.Start();
        UpdateOverlay();
    }

    private void OnVideoPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(VideoItemViewModel.IsPlaying) && _viewModel is not null)
        {
            UpdateTargetHeight(_viewModel);
        }
    }

    private void OnVideoFrameSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_viewModel is not null)
        {
            UpdateTargetHeight(_viewModel);
        }
    }

    /// <summary>
    /// Tells the player how tall the sidebar video surface is, in physical
    /// pixels, so adaptive streams can pick the matching resolution.
    /// </summary>
    private void UpdateTargetHeight(VideoItemViewModel viewModel)
    {
        var width = VideoFrame.ActualWidth;
        var height = VideoFrame.ActualHeight;
        if (height <= 0 && width > 0)
        {
            height = width * 9.0 / 16.0;
        }

        if (height <= 0)
        {
            return;
        }

        viewModel.SetCropGeometry(width > 0 ? width : height * 16.0 / 9.0, height);

        var scale = VisualTreeHelper.GetDpi(this).DpiScaleY;
        if (scale <= 0)
        {
            scale = 1.0;
        }

        viewModel.SetTargetHeight((int)Math.Ceiling(height * scale));
    }

    private void AttachVideoView(VideoItemViewModel viewModel)
    {
        if (_videoView is not null)
        {
            return;
        }

        try
        {
            var videoView = new WinFormsVideoView
            {
                Dock = System.Windows.Forms.DockStyle.Fill,
                BackColor = System.Drawing.Color.Black,
                Cursor = System.Windows.Forms.Cursors.Hand,
                MediaPlayer = viewModel.MediaPlayer,
            };
            videoView.Click += OnVideoViewClick;

            _videoView = videoView;
            VideoHost.Child = videoView;
            viewModel.AttachView();
            UpdateTargetHeight(viewModel);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SideHos: could not attach the video surface. {ex}");
        }
    }

    private void AttachOverlayWindow(VideoItemViewModel viewModel)
    {
        if (_overlayWindow is not null)
        {
            if (_overlay is not null)
            {
                _overlay.DataContext = viewModel;
            }

            return;
        }

        var owner = Window.GetWindow(this);
        if (owner is null)
        {
            return;
        }

        var overlay = new PlaybackOverlay { DataContext = viewModel };
        overlay.PreviewMouseWheel += OnOverlayPreviewMouseWheel;

        _overlay = overlay;
        _overlayWindow = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false,
            Focusable = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Owner = owner,
            Content = overlay,
        };
    }

    private void OnVideoViewClick(object? sender, EventArgs e)
        => _viewModel?.OpenMaximizedCommand.Execute(null);

    private void Card_Unloaded(object sender, RoutedEventArgs e)
    {
        _overlayTimer.Stop();
        DetachVideoView();
        CloseOverlayWindow();
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnVideoPropertyChanged;
        }

        _viewModel = null;
    }

    private void DetachVideoView()
    {
        var videoView = _videoView;
        _videoView = null;

        if (videoView is null)
        {
            return;
        }

        try
        {
            videoView.Click -= OnVideoViewClick;
            VideoHost.Child = null;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SideHos: could not detach the video host. {ex}");
        }

        try
        {
            videoView.Dispose();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SideHos: could not dispose the video view. {ex}");
        }
    }

    private void CloseOverlayWindow()
    {
        var window = _overlayWindow;
        var overlay = _overlay;
        _overlayWindow = null;
        _overlay = null;

        if (overlay is not null)
        {
            overlay.PreviewMouseWheel -= OnOverlayPreviewMouseWheel;
            overlay.DataContext = null;
        }

        if (window is null)
        {
            return;
        }

        try
        {
            window.Content = null;
            if (window.IsLoaded)
            {
                window.Close();
            }
            else
            {
                // Never shown: drop the owner link so the hidden window can be collected.
                window.Owner = null;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SideHos: could not close the overlay window. {ex}");
        }
    }

    private void OnCardIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            UpdateOverlay();
        }
        else
        {
            HideOverlay();
        }
    }

    private void OnOverlayTimerTick(object? sender, EventArgs e) => UpdateOverlay();

    private void UpdateOverlay()
    {
        if (_overlayWindow is null || _overlay is null || _viewModel is null || !IsLoaded)
        {
            return;
        }

        if (!IsVisible || _viewModel.HasError || !CanShowOverlay())
        {
            HideOverlay();
            return;
        }

        var screenRect = GetVideoScreenRect();
        if (screenRect.Width <= 0 || screenRect.Height <= 0)
        {
            HideOverlay();
            return;
        }

        if (!IsPointerOverVideo(screenRect) && !IsOverlayInteracting())
        {
            HideOverlay();
            return;
        }

        PositionOverlay(screenRect);
        if (!_overlayWindow.IsVisible)
        {
            _overlayWindow.Show();
        }
    }

    private bool CanShowOverlay()
    {
        var owner = _overlayWindow?.Owner ?? Window.GetWindow(this);
        if (owner is null || !owner.IsVisible)
        {
            return false;
        }

        // The tray hide uses ShowWindow(SW_HIDE); WPF IsVisible does not change.
        var handle = new WindowInteropHelper(owner).Handle;
        if (handle != IntPtr.Zero && !NativeMethods.IsWindowVisible(handle))
        {
            return false;
        }

        // A separate window cannot be clipped by the scroll viewport, so hide
        // the overlay when the card is only partly visible.
        var scrollViewer = FindScrollViewer();
        if (scrollViewer is not null)
        {
            var bounds = VideoFrame.TransformToVisual(scrollViewer).TransformBounds(
                new Rect(0, 0, VideoFrame.ActualWidth, VideoFrame.ActualHeight));
            if (bounds.Top < -0.5 ||
                bounds.Left < -0.5 ||
                bounds.Bottom > scrollViewer.ViewportHeight + 0.5 ||
                bounds.Right > scrollViewer.ViewportWidth + 0.5)
            {
                return false;
            }
        }

        return true;
    }

    private Rect GetVideoScreenRect()
    {
        var topLeft = VideoFrame.PointToScreen(new Point(0, 0));
        var bottomRight = VideoFrame.PointToScreen(new Point(VideoFrame.ActualWidth, VideoFrame.ActualHeight));
        return new Rect(
            Math.Min(topLeft.X, bottomRight.X),
            Math.Min(topLeft.Y, bottomRight.Y),
            Math.Abs(bottomRight.X - topLeft.X),
            Math.Abs(bottomRight.Y - topLeft.Y));
    }

    private static bool IsPointerOverVideo(Rect screenRect)
    {
        var cursor = System.Windows.Forms.Cursor.Position;
        return screenRect.Contains(cursor.X, cursor.Y);
    }

    private bool IsOverlayInteracting()
        => _overlay is not null &&
           Mouse.Captured is DependencyObject captured &&
           _overlay.IsAncestorOf(captured);

    private void PositionOverlay(Rect screenRect)
    {
        if (_overlayWindow is null)
        {
            return;
        }

        var source = PresentationSource.FromVisual(VideoFrame);
        var target = source?.CompositionTarget;
        if (target is null)
        {
            return;
        }

        var topLeft = target.TransformFromDevice.Transform(new Point(screenRect.Left, screenRect.Top));
        var bottomRight = target.TransformFromDevice.Transform(new Point(screenRect.Right, screenRect.Bottom));
        _overlayWindow.Left = Math.Min(topLeft.X, bottomRight.X);
        _overlayWindow.Top = Math.Min(topLeft.Y, bottomRight.Y);
        _overlayWindow.Width = Math.Max(1, Math.Abs(bottomRight.X - topLeft.X));
        _overlayWindow.Height = Math.Max(1, Math.Abs(bottomRight.Y - topLeft.Y));
    }

    private void HideOverlay()
    {
        if (_overlayWindow is { IsVisible: true })
        {
            _overlayWindow.Hide();
        }
    }

    private void OnOverlayPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var scrollViewer = FindScrollViewer();
        if (scrollViewer is null)
        {
            return;
        }

        scrollViewer.ScrollToVerticalOffset(scrollViewer.VerticalOffset - (e.Delta / 120.0) * 48.0);
        e.Handled = true;
    }

    private ScrollViewer? FindScrollViewer()
    {
        DependencyObject? current = VisualTreeHelper.GetParent(this);
        while (current is not null)
        {
            if (current is ScrollViewer scrollViewer)
            {
                return scrollViewer;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }
}
