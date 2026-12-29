using System.Windows;
using System.Windows.Controls;

namespace SideHos.App.Views;

/// <summary>Close button and error text layered above the maximized video surface.</summary>
public partial class MaximizedOverlay : UserControl
{
    public MaximizedOverlay()
    {
        InitializeComponent();
    }

    public event EventHandler? CloseRequested;

    private void CloseButton_Click(object sender, RoutedEventArgs e)
        => CloseRequested?.Invoke(this, EventArgs.Empty);
}
