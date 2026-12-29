using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media.Imaging;

namespace SideHos.App.Converters;

/// <summary>Turns the measured width of a video frame into a 16:9 height.</summary>
public sealed class AspectHeightConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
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

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => DependencyProperty.UnsetValue;
}

public sealed class BooleanToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => value is Visibility.Visible;
}

public sealed class InverseBooleanToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => value is not Visibility.Visible;
}

public sealed class InverseBooleanConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => value is bool flag ? !flag : true;

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => value is bool flag ? !flag : false;
}

/// <summary>Loads a thumbnail URL into a BitmapImage for the favorites list.</summary>
public sealed class StringToImageSourceConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is string url &&
            !string.IsNullOrWhiteSpace(url) &&
            Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return new BitmapImage(uri);
        }

        return null;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => DependencyProperty.UnsetValue;
}
