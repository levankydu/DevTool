using Avalonia.Data.Converters;
using System.Globalization;

namespace PathwayDevTool.Converters
{
    public class BuildTimeAgoConverter : IValueConverter
    {
        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            if (value is not DateTime dt) return "-";
            var ts = DateTime.Now - dt;
            if (ts.TotalSeconds < 60) return $"{(int)ts.TotalSeconds}s ago";
            if (ts.TotalMinutes < 60) return $"{(int)ts.TotalMinutes}m ago";
            if (ts.TotalHours < 24)
            {
                var h = (int)ts.TotalHours;
                var m = (int)(ts.TotalMinutes % 60);
                return m > 0 ? $"{h}h {m}m ago" : $"{h}h ago";
            }
            return $"{(int)ts.TotalDays}d ago";
        }

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotImplementedException();
    }
}
