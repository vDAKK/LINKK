using System.Globalization;
using Avalonia.Data.Converters;

namespace LINKK.Desktop.Views;

/// <summary>
/// Returns the numeric label of the Options wizard step: "4" in ItemsOnly
/// mode (Mode → Selection → ItemsMapping → Options) and "3" otherwise
/// (Mode → Selection → Options). Bound from the step indicator pill.
/// </summary>
public sealed class OptionsStepLabelConverter : IValueConverter
{
    public static readonly OptionsStepLabelConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is bool b && b ? "4" : "3";

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Avalonia.Data.BindingOperations.DoNothing;
}
