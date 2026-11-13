using System.Globalization;
using System.Windows;
using System.Windows.Data;
using PWE.Core.Domain;

namespace PWE.App.Views;

public sealed class LocalTimeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is DateTimeOffset date ? date.ToLocalTime().ToString("g",culture) : "—";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => DependencyProperty.UnsetValue;
}
public sealed class SizeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is long size ? size.ToString("N0",culture) : "—";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => DependencyProperty.UnsetValue;
}
public sealed class EntryGlyphConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is EntryKind.File ? "📄" : value is EntryKind.ReparseDirectory ? "🔗" : "📁";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => DependencyProperty.UnsetValue;
}

public sealed class GridLengthConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => new GridLength(value is double width ? width : 300);
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is GridLength length && length.IsAbsolute ? length.Value : 300d;
}
