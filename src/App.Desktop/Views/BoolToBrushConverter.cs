using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace LINKK.Desktop.Views;

/// <summary>
/// Converts a bool to a green / red brush, used for connection status text.
/// Also exposes static label and not-empty converters used elsewhere in views.
/// </summary>
public sealed class BoolToBrushConverter : IValueConverter
{
    public static readonly BoolToBrushConverter Instance = new();
    public static readonly LabelConverter LabelInstance = new();
    public static readonly NotEmptyConverter NotEmptyInstance = new();

    private static readonly IBrush GreenBrush = new SolidColorBrush(Color.FromRgb(22, 163, 74));
    private static readonly IBrush RedBrush = new SolidColorBrush(Color.FromRgb(220, 38, 38));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? GreenBrush : RedBrush;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Avalonia.Data.BindingOperations.DoNothing;

    public sealed class LabelConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            value is true ? "Connecté" : "Non connecté";

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            Avalonia.Data.BindingOperations.DoNothing;
    }

    public sealed class NotEmptyConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            value is string s && !string.IsNullOrWhiteSpace(s);

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            Avalonia.Data.BindingOperations.DoNothing;
    }
}
