using System.IO;
using System.Windows;
using TagEverything.Core.Services;
using TagEverything.UI.Converters;

namespace TagEverything.UI.Views;

public sealed record BatchImportOptions(IReadOnlyList<string> Tags, bool ReviewEach);

public partial class BatchImportWindow : Window
{
    public BatchImportOptions Options { get; private set; } = new([], false);
    public BatchImportWindow(IReadOnlyList<string> paths, FolderImportResult? discovery = null)
    {
        InitializeComponent();
        SummaryText.Text = $"导入 {paths.Count} 个文件";
        FilesList.ItemsSource = discovery == null ? paths.Select(p => Path.GetFileName(p)).ToList() : paths;
        if (discovery != null)
        {
            var size = new FileSizeConverter().Convert(discovery.TotalBytes, typeof(string), null!, System.Globalization.CultureInfo.CurrentCulture);
            SummaryText.Text += $" · {size}";
            if (discovery.SkippedEntries > 0)
            {
                SkippedText.Text = $"跳过 {discovery.SkippedEntries} 个路径，包括库内路径、链接或无法读取的条目。";
                SkippedText.Visibility = Visibility.Visible;
            }
        }
    }
    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        var tags = TagsInput.Text.Split([' ', ',', '，', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        Options = new(tags, ReviewEachBox.IsChecked == true);
        DialogResult = true;
    }
}
