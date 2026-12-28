using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using SideHos.App.ViewModels;

namespace SideHos.App.Views;

/// <summary>Hover controls drawn over the video in a separate transparent window.</summary>
public partial class PlaybackOverlay : UserControl
{
    public PlaybackOverlay()
    {
        InitializeComponent();

        ProgressSlider.AddHandler(
            Thumb.DragStartedEvent,
            new DragStartedEventHandler(OnSeekDragStarted));
        ProgressSlider.AddHandler(
            Thumb.DragCompletedEvent,
            new DragCompletedEventHandler(OnSeekDragCompleted));
    }

    private void OnSeekDragStarted(object sender, DragStartedEventArgs e)
    {
        (DataContext as VideoItemViewModel)?.BeginSeek();
    }

    private void OnSeekDragCompleted(object sender, DragCompletedEventArgs e)
    {
        (DataContext as VideoItemViewModel)?.EndSeek(ProgressSlider.Value);
    }
}
