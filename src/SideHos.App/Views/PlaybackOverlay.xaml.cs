using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SideHos.App.ViewModels;

namespace SideHos.App.Views;

/// <summary>Hover controls drawn over the WinUI video surface.</summary>
public partial class PlaybackOverlay : UserControl
{
    public PlaybackOverlay()
    {
        InitializeComponent();
    }

    private void Overlay_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (e.Handled || (e.OriginalSource is DependencyObject source && IsInteractive(source)))
        {
            return;
        }

        (DataContext as VideoItemViewModel)?.OpenMaximizedCommand.Execute(null);
        e.Handled = true;
    }

    private bool IsInteractive(DependencyObject source)
    {
        DependencyObject? current = source;
        while (current is not null && !ReferenceEquals(current, this))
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
