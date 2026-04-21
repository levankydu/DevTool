using System.Globalization;
using System.Windows.Data;

namespace PathwayDevTool.Converters
{
    public class TimeAgoConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is not TimeSpan timeSpan)
                return "-";

            if (timeSpan.TotalSeconds < 1)
                return "< 1s";

            if (timeSpan.TotalSeconds < 60)
                return $"{(int)timeSpan.TotalSeconds}s";

            if (timeSpan.TotalMinutes < 60)
            {
                var minutes = (int)timeSpan.TotalMinutes;
                var seconds = (int)(timeSpan.TotalSeconds % 60);
                return seconds > 0 ? $"{minutes}m {seconds}s" : $"{minutes}m";
            }

            var hours = (int)timeSpan.TotalHours;
            var mins = (int)(timeSpan.TotalMinutes % 60);
            return mins > 0 ? $"{hours}h {mins}m" : $"{hours}h";
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotImplementedException();
        }
    }
}
