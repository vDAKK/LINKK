using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace LINKK.Desktop.Views;

/// <summary>
/// Picks a foreground brush for a journal line based on its leading marker:
/// "FATAL", "X " or "  ! " → danger red, "⚠" → warning amber, anything else → default text.
/// Lets the journal stay a flat list of strings while still surfacing severity visually.
/// </summary>
public sealed class LogLineToBrushConverter : IValueConverter
{
    public static readonly LogLineToBrushConverter Instance = new();

    private static readonly IBrush Danger = new SolidColorBrush(Color.FromRgb(220, 38, 38));
    private static readonly IBrush Warn = new SolidColorBrush(Color.FromRgb(180, 83, 9));
    private static readonly IBrush Default = new SolidColorBrush(Color.FromRgb(31, 41, 55));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string s)
        {
            return Default;
        }
        // Strip the timestamp prefix "[HH:mm:ss] " so we look at the actual content.
        var idx = s.IndexOf("] ", StringComparison.Ordinal);
        var body = idx >= 0 && idx + 2 < s.Length ? s[(idx + 2)..] : s;
        if (body.StartsWith("FATAL", StringComparison.Ordinal)
            || body.StartsWith("X ", StringComparison.Ordinal)
            || body.StartsWith("  X ", StringComparison.Ordinal)
            || body.StartsWith("  ! ", StringComparison.Ordinal)
            || body.StartsWith("      ! ", StringComparison.Ordinal))
        {
            return Danger;
        }
        if (body.StartsWith("⚠", StringComparison.Ordinal))
        {
            return Warn;
        }
        return Default;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Avalonia.Data.BindingOperations.DoNothing;
}
