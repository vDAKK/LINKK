using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace LINKK.Desktop.Views;

/// <summary>
/// Converts a bool to a green / muted brush. Used for connection status text.
/// Pass an explicit fallback brush via parameter is not supported here for simplicity.
/// </summary>
public sealed class BoolToBrushConverter : IValueConverter
{
    public static readonly BoolToBrushConverter Instance = new();

    private static readonly IBrush GreenBrush = new SolidColorBrush(Color.FromRgb(46, 160, 67));
    private static readonly IBrush RedBrush = new SolidColorBrush(Color.FromRgb(207, 34, 46));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? GreenBrush : RedBrush;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Avalonia.Data.BindingOperations.DoNothing;
}
