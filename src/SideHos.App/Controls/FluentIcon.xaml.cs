using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace SideHos.App.Controls;

/// <summary>
/// Draws one icon from the Fluent System Icons set. The glyph is a vector
/// path, not an icon font, and keeps its 20x20 grid at any size.
/// </summary>
public sealed partial class FluentIcon : UserControl
{
    public static readonly DependencyProperty DataProperty =
        DependencyProperty.Register(
            nameof(Data),
            typeof(Geometry),
            typeof(FluentIcon),
            new PropertyMetadata(null, OnDataChanged));

    public FluentIcon()
    {
        InitializeComponent();
    }

    public Geometry? Data
    {
        get => (Geometry?)GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    private static void OnDataChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FluentIcon icon)
        {
            icon.GlyphPath.Data = e.NewValue as Geometry;
        }
    }
}
