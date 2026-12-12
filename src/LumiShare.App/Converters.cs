using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using LumiShare.Core.Network;

namespace LumiShare.App;

public sealed class BoolToBrushConverter : IValueConverter
{
    public Brush TrueBrush { get; set; } = Brushes.LimeGreen;
    public Brush FalseBrush { get; set; } = Brushes.Gray;
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? TrueBrush : FalseBrush;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class BoolToOpacityConverter : IValueConverter
{
    public double TrueOpacity { get; set; } = 1;
    public double FalseOpacity { get; set; } = 0.45;
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? TrueOpacity : FalseOpacity;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class KindGlyphConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is PeerKind kind
            ? kind switch
            {
                PeerKind.Phone => "\uE8EA",
                PeerKind.Tablet or PeerKind.Pad => "\uE70A",
                PeerKind.Computer => "\uE7F4",
                _ => "\uE772",
            }
            : "\uE772";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class BytesConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var b = value switch
        {
            long l => l,
            int i => i,
            double d => (long)d,
            _ => 0L,
        };
        if (b >= 1L << 30) return $"{b / 1073741824.0:F2} GB";
        if (b >= 1L << 20) return $"{b / 1048576.0:F1} MB";
        if (b >= 1024) return $"{b / 1024.0:F1} KB";
        return $"{b} B";
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class TimeAgoConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not DateTimeOffset t) return "";
        var d = DateTimeOffset.UtcNow - t;
        if (d.TotalSeconds < 10) return "刚刚";
        if (d.TotalMinutes < 1) return $"{(int)d.TotalSeconds} 秒前";
        if (d.TotalHours < 1) return $"{(int)d.TotalMinutes} 分钟前";
        if (d.TotalDays < 1) return $"{(int)d.TotalHours} 小时前";
        return t.ToLocalTime().ToString("MM-dd HH:mm");
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}
