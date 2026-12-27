using System.Globalization;
using System.Windows.Controls;
using System.Windows.Data;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace TagEverything.UI.Controls;

public partial class FileInspector : UserControl
{
    public FileInspector()
    {
        InitializeComponent();
        FileName.TargetUpdated += (_, _) => Scroller.ScrollToTop();
    }
}

public sealed class MediaSummaryConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string json || string.IsNullOrWhiteSpace(json)) return "";
        try
        {
            var info = JObject.Parse(json);
            var parts = new List<string>();
            if (info["Resolution"]?.ToString() is { Length: > 0 } resolution) parts.Add(resolution);
            if (double.TryParse(info["Duration"]?.ToString(), out var seconds) && seconds is > 0 and < 8640000)
                parts.Add(TimeSpan.FromSeconds(seconds).ToString(@"hh\:mm\:ss"));
            if (info["Codec"]?.ToString() is { Length: > 0 } codec) parts.Add(codec);
            return string.Join("  ·  ", parts);
        }
        catch (JsonException) { return ""; }
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
