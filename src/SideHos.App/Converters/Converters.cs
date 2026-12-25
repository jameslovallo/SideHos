using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace SideHos.App.Converters;

/// <summary>Turns the measured width of a video frame into a 16:9 height.</summary>
public sealed class AspectHeightConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is double width && double.IsFinite(width) && width > 0)
        {
            var ratio = 9.0 / 16.0;
            if (parameter is string text &&
                text.Split(':') is [var w, var h] &&
                double.TryParse(w, CultureInfo.InvariantCulture, out var pw) &&
                double.TryParse(h, CultureInfo.InvariantCulture, out var ph) &&
                pw > 0 && ph > 0)
            {
                ratio = ph / pw;
            }

            return Math.Round(width * ratio, 2);
        }

        return 0d;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class InverseBooleanToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class InverseBooleanConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool flag ? !flag : true;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool flag ? !flag : false;
}
