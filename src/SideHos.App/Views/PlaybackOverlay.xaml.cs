using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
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

    private void Overlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled || (e.OriginalSource is DependencyObject source && IsInteractive(source)))
        {
            return;
        }

        (DataContext as VideoItemViewModel)?.OpenMaximizedCommand.Execute(null);
    }

    private bool IsInteractive(DependencyObject source)
    {
        DependencyObject? current = source;
        while (current is not null && !ReferenceEquals(current, this))
        {
            if (current is ButtonBase or Thumb or Slider or TextBoxBase)
            {
                return true;
            }

            current = current is Visual or Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }
}
