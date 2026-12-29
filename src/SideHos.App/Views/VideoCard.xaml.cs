using System.ComponentModel;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using LibVLCSharp.Platforms.Windows;
using SideHos.App.ViewModels;

namespace SideHos.App.Views;

/// <summary>
/// Hosts one <see cref="VideoItemViewModel"/> in a WinUI VideoView (SwapChainPanel).
/// Hover controls live in the same visual tree, so no overlay window is needed.
/// </summary>
public partial class VideoCard : UserControl
{
    private const double CornerRadiusSize = 8;

    private VideoItemViewModel? _viewModel;
    private string[]? _swapChainOptions;
    private SwapChainPanel? _swapChainPanel;
    private bool _viewAttached;

    public VideoCard()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnVideoPropertyChanged;
        }

        _viewModel = args.NewValue as VideoItemViewModel;
        if (_viewModel is not null && IsLoaded)
        {
            _viewModel.PropertyChanged += OnVideoPropertyChanged;
            AttachToViewModel();
        }

        UpdateFrameSize();
    }

    private void Card_Loaded(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnVideoPropertyChanged;
        }

        _viewModel = DataContext as VideoItemViewModel;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnVideoPropertyChanged;
        }

        UpdateFrameSize();
        AttachToViewModel();
        UpdateCornerClip();
        EnsureSwapChainPanelRounded();
        if (_viewModel is not null)
        {
            UpdateTargetHeight(_viewModel);
            UpdateCropGeometry(_viewModel);
        }
    }

    private void Card_Unloaded(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnVideoPropertyChanged;
        }

        try
        {
            VideoView.MediaPlayer = null;
        }
        catch
        {
            // Best effort while unloading.
        }

        _viewModel?.DetachView();
        _viewModel = null;
        _viewAttached = false;
        _swapChainOptions = null;
        if (_swapChainPanel is not null)
        {
            _swapChainPanel.SizeChanged -= SwapChainPanel_SizeChanged;
            _swapChainPanel = null;
        }
    }

    private void VideoView_Initialized(object? sender, InitializedEventArgs e)
    {
        _swapChainOptions = e.SwapChainOptions;
        AttachToViewModel();
        EnsureSwapChainPanelRounded();
    }

    private void AttachToViewModel()
    {
        if (_viewAttached || _viewModel is null || _swapChainOptions is null)
        {
            return;
        }

        _viewAttached = true;
        _viewModel.AttachView(_swapChainOptions);
        try
        {
            VideoView.MediaPlayer = _viewModel.MediaPlayer;
        }
        catch
        {
            // The error overlay shows the player error if the view cannot attach.
        }

        UpdateTargetHeight(_viewModel);
        UpdateCropGeometry(_viewModel);
    }

    private void OnVideoPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_viewModel is not null &&
            e.PropertyName is nameof(VideoItemViewModel.IsPlaying) or nameof(VideoItemViewModel.HasError))
        {
            UpdateTargetHeight(_viewModel);
            UpdateCropGeometry(_viewModel);
        }
    }

    private void VideoFrame_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateFrameSize();
        UpdateCornerClip();
        UpdateSwapChainPanelClip();
        if (_viewModel is not null)
        {
            UpdateTargetHeight(_viewModel);
            UpdateCropGeometry(_viewModel);
        }
    }

    /// <summary>
    /// Clips the card, its overlay, and its error layer to rounded corners.
    /// </summary>
    private void UpdateCornerClip()
        => ApplyRoundedClip(VideoFrame, VideoFrame.ActualWidth, VideoFrame.ActualHeight);

    /// <summary>
    /// LibVLC draws into a SwapChainPanel inside the VideoView template. Clip
    /// that panel too, because a parent's rounded corners do not clip it.
    /// </summary>
    private void EnsureSwapChainPanelRounded()
    {
        if (_swapChainPanel is null)
        {
            _swapChainPanel = FindDescendant<SwapChainPanel>(VideoView);
            if (_swapChainPanel is not null)
            {
                _swapChainPanel.CornerRadius = new CornerRadius(CornerRadiusSize);
                _swapChainPanel.SizeChanged += SwapChainPanel_SizeChanged;
            }
        }

        UpdateSwapChainPanelClip();
    }

    private void SwapChainPanel_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateSwapChainPanelClip();

    private void UpdateSwapChainPanelClip()
    {
        if (_swapChainPanel is null)
        {
            return;
        }

        ApplyRoundedClip(_swapChainPanel, _swapChainPanel.ActualWidth, _swapChainPanel.ActualHeight);
    }

    /// <summary>
    /// Clips a visual with the compositor. RectangleGeometry.Clip has no corner
    /// radius, so a rounded clip needs a composition geometric clip.
    /// </summary>
    private static void ApplyRoundedClip(UIElement element, double width, double height)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        if (width <= 0 || height <= 0)
        {
            visual.Clip = null;
            return;
        }

        var compositor = visual.Compositor;
        var geometry = compositor.CreateRoundedRectangleGeometry();
        geometry.Size = new Vector2((float)width, (float)height);
        geometry.CornerRadius = new Vector2((float)CornerRadiusSize, (float)CornerRadiusSize);
        visual.Clip = compositor.CreateGeometricClip(geometry);
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match)
            {
                return match;
            }

            var nested = FindDescendant<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private void UpdateFrameSize()
    {
        var width = VideoFrame.ActualWidth;
        if (width <= 0)
        {
            return;
        }

        var height = Math.Round(width * 9.0 / 16.0, 2);
        // Height starts as NaN (Auto). Any comparison with NaN is false, so the
        // NaN check is required or the frame never gets a height, the VideoView
        // stays 0 px tall, and LibVLCSharp never creates its swap chain.
        if (double.IsNaN(VideoFrame.Height) || Math.Abs(VideoFrame.Height - height) > 0.5)
        {
            VideoFrame.Height = height;
        }
    }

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

        var scale = VideoFrame.XamlRoot?.RasterizationScale ?? 1.0;
        if (scale <= 0)
        {
            scale = 1.0;
        }

        viewModel.SetTargetHeight((int)Math.Ceiling(height * scale));
    }

    private void UpdateCropGeometry(VideoItemViewModel viewModel)
    {
        if (VideoFrame.ActualWidth <= 0 || VideoFrame.ActualHeight <= 0)
        {
            return;
        }

        viewModel.SetCropGeometry(VideoFrame.ActualWidth, VideoFrame.ActualHeight);
    }

    private void VideoFrame_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (_viewModel is { HasError: false })
        {
            Overlay.Visibility = Visibility.Visible;
        }
    }

    private void VideoFrame_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(VideoFrame).Position;
        if (point.X <= 0 || point.Y <= 0 || point.X >= VideoFrame.ActualWidth || point.Y >= VideoFrame.ActualHeight)
        {
            Overlay.Visibility = Visibility.Collapsed;
        }
    }

    private void VideoFrame_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (e.Handled || _viewModel is null || _viewModel.HasError)
        {
            return;
        }

        if (e.OriginalSource is DependencyObject source && IsInteractive(source))
        {
            return;
        }

        _viewModel.OpenMaximizedCommand.Execute(null);
        e.Handled = true;
    }

    private static bool IsInteractive(DependencyObject source)
    {
        DependencyObject? current = source;
        while (current is not null)
        {
            if (current is ButtonBase or Slider or TextBox)
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }
}
