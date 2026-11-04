using Avalonia.Data.Converters;
using System.Globalization;

namespace PathwayDevTool.Converters
{
    public class TimeAgoConverter : IValueConverter
    {
        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            if (value is not TimeSpan timeSpan) return "-";
            if (timeSpan.TotalSeconds < 1) return "< 1s";
            if (timeSpan.TotalSeconds < 60) return $"{(int)timeSpan.TotalSeconds}s";
            if (timeSpan.TotalMinutes < 60)
            {
                var m = (int)timeSpan.TotalMinutes;
                var s = (int)(timeSpan.TotalSeconds % 60);
                return s > 0 ? $"{m}m {s}s" : $"{m}m";
            }
            var h = (int)timeSpan.TotalHours;
            var mins = (int)(timeSpan.TotalMinutes % 60);
            return mins > 0 ? $"{h}h {mins}m" : $"{h}h";
        }

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotImplementedException();
    }
}
