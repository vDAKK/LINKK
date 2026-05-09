using System.Globalization;
using Avalonia.Data.Converters;

namespace LINKK.Desktop.Views;

/// <summary>
/// Helpers to drive <c>IsVisible</c> bindings from a collection's <c>Count</c>
/// property without writing custom IsZero/IsNonZero markup at every call site.
/// </summary>
public static class CountToBoolConverter
{
    public static readonly IsZeroConverter IsZero = new();
    public static readonly IsNonZeroConverter IsNonZero = new();

    public sealed class IsZeroConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            value is int n ? n == 0 : value is null;

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            Avalonia.Data.BindingOperations.DoNothing;
    }

    public sealed class IsNonZeroConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            value is int n && n > 0;

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            Avalonia.Data.BindingOperations.DoNothing;
    }
}
