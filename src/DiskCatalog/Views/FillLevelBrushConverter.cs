using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace DiskCatalog.Views;

/// <summary>Цвет индикатора заполнения: зелёный, жёлтый или красный по проценту.</summary>
public sealed class FillLevelBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var percent = value switch
        {
            double d => d,
            float f => f,
            int i => i,
            long l => l,
            _ => 0
        };

        var key = percent >= 90 ? "DangerBrush" : percent >= 70 ? "WarningBrush" : "SuccessBrush";
        return Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
