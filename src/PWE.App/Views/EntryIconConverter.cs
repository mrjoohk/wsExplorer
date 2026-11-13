using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using PWE.Core.Domain;

namespace PWE.App.Views;

internal static class EntryIcons
{
    internal static readonly DrawingImage Folder = Create("M1.5,4 L6,4 7.3,5.5 14.5,5.5 14.5,12.5 1.5,12.5 Z");
    internal static readonly DrawingImage File = Create("M4,1.5 L9,1.5 12.5,5 12.5,14.5 4,14.5 Z M9,1.5 L9,5 12.5,5");
    internal static readonly DrawingImage LinkFolder = Create("M1.5,4 L6,4 7.3,5.5 14.5,5.5 14.5,12.5 1.5,12.5 Z M6,10 L10,10 M8,8 L10,10 8,12");

    private static DrawingImage Create(string path)
    {
        var pen = new Pen(new SolidColorBrush(Color.FromRgb(71, 85, 105)), 1.4)
        {
            StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round
        };
        var image = new DrawingImage(new GeometryDrawing(null, pen, Geometry.Parse(path)));
        image.Freeze();
        return image;
    }
}

public sealed class EntryIconConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        EntryKind.File => EntryIcons.File,
        EntryKind.ReparseDirectory => EntryIcons.LinkFolder,
        _ => EntryIcons.Folder
    };
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => DependencyProperty.UnsetValue;
}

public sealed class TreeEntryIconConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values.Length > 0 && values[0] is true ? EntryIcons.File :
        values.Length > 1 && values[1] is true ? EntryIcons.LinkFolder : EntryIcons.Folder;
    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
