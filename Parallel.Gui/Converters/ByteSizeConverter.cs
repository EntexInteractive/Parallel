using System.Globalization;
using Avalonia.Data.Converters;
using Parallel.Core.Files.Formatting;

namespace Parallel.Gui.Converters;

/// <summary>Formats a byte count as "12.3 MB".</summary>
public sealed class ByteSizeConverter : IValueConverter
{
    public static ByteSizeConverter Instance { get; } = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        long l => ByteSize.Format(l),
        int i => ByteSize.Format(i),
        _ => string.Empty,
    };

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
