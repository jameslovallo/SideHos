using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using SideHos.App.ViewModels;
using WinFormsVideoView = LibVLCSharp.WinForms.VideoView;

namespace SideHos.App.Views;

/// <summary>
/// Hosts the native LibVLC video surface for one <see cref="VideoItemViewModel"/>.
/// The player itself is owned by the view model so it survives recycling of the visual.
/// </summary>
public partial class VideoCard : UserControl
{
    private WinFormsVideoView? _videoView;
    private VideoItemViewModel? _viewModel;

    public VideoCard()
    {
        InitializeComponent();

        ProgressSlider.AddHandler(
            Thumb.DragStartedEvent,
            new DragStartedEventHandler(OnSeekDragStarted));
        ProgressSlider.AddHandler(
            Thumb.DragCompletedEvent,
            new DragCompletedEventHandler(OnSeekDragCompleted));
    }

    private void Card_Loaded(object sender, RoutedEventArgs e)
    {
        if (_videoView is not null || DataContext is not VideoItemViewModel viewModel)
        {
            return;
        }

        _viewModel = viewModel;

        try
        {
            var videoView = new WinFormsVideoView
            {
                Dock = System.Windows.Forms.DockStyle.Fill,
                BackColor = System.Drawing.Color.Black,
                MediaPlayer = viewModel.MediaPlayer,
            };

            _videoView = videoView;
            VideoHost.Child = videoView;
            viewModel.AttachView();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SideHos: could not attach the video surface. {ex}");
        }
    }

    private void Card_Unloaded(object sender, RoutedEventArgs e)
    {
        DetachVideoView();
    }

    private void DetachVideoView()
    {
        var videoView = _videoView;
        _videoView = null;
        _viewModel = null;

        if (videoView is null)
        {
            return;
        }

        try
        {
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

    private void OnSeekDragStarted(object sender, DragStartedEventArgs e)
    {
        _viewModel?.BeginSeek();
    }

    private void OnSeekDragCompleted(object sender, DragCompletedEventArgs e)
    {
        _viewModel?.EndSeek(ProgressSlider.Value);
    }
}
