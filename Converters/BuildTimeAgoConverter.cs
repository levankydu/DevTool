using System.Globalization;
using System.Windows.Data;

namespace PathwayDevTool.Converters
{
    public class BuildTimeAgoConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is not DateTime dateTime)
                return "-";

            var timeSpan = DateTime.Now - dateTime;

            if (timeSpan.TotalSeconds < 60)
                return $"{(int)timeSpan.TotalSeconds}s ago";

            if (timeSpan.TotalMinutes < 60)
            {
                var minutes = (int)timeSpan.TotalMinutes;
                return $"{minutes}m ago";
            }

            if (timeSpan.TotalHours < 24)
            {
                var hours = (int)timeSpan.TotalHours;
                var minutes = (int)(timeSpan.TotalMinutes % 60);
                return minutes > 0 ? $"{hours}h {minutes}m ago" : $"{hours}h ago";
            }

            var days = (int)timeSpan.TotalDays;
            return $"{days}d ago";
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotImplementedException();
        }
    }
}
