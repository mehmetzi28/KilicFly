using System.Collections.Concurrent;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KilicFly.App.Controls;

/// <summary>
/// Turns an aircraft type's id into a brush with its photo, cropped to fill. The parameter is the width in pixels to
/// decode at. A type without a photo gets a plain panel.
/// </summary>
public sealed class AircraftPhoto : IValueConverter
{
    private const long Beaver = 15; // its nose is at the left edge, so the crop keeps that side
    private static readonly ConcurrentDictionary<(long, int), Brush> Cache = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not long id) return null;
        var width = int.TryParse(parameter as string, NumberStyles.Integer, CultureInfo.InvariantCulture, out var w) ? w : 640;
        return Cache.GetOrAdd((id, width), k => Load(k.Item1, k.Item2));
    }

    private static Brush Load(long id, int width)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri($"pack://application:,,,/Assets/Aircraft/{id.ToString("00", CultureInfo.InvariantCulture)}.jpg");
            image.DecodePixelWidth = width;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            var brush = new ImageBrush(image) { Stretch = Stretch.UniformToFill, AlignmentX = id == Beaver ? AlignmentX.Left : AlignmentX.Center };
            RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.HighQuality);
            brush.Freeze();
            return brush;
        }
        catch (Exception ex) when (ex is System.IO.IOException or NotSupportedException or System.IO.FileFormatException)
        {
            return (Brush)Application.Current.FindResource("Line");
        }
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
