using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace ModsDude.Client.Wpf.Shared.Converters;

/// <summary>The left margin that nests a list row under the one above it, from its depth.</summary>
public sealed class NestingIndentConverter : IValueConverter
{
    /// <summary>A checkbox and the gap after it, so a nested row's box sits under its parent's name.</summary>
    private const double _step = 28;


    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => new Thickness(value is int depth ? depth * _step : 0, 0, 0, 0);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
