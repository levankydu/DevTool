using Avalonia.Data.Converters;
using System.Globalization;

namespace PathwayDevTool.Converters
{
    public class RunStopTextConverter : IValueConverter
    {
        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
            => value is bool isRunning && isRunning ? "Stop" : "Run";

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }
}
