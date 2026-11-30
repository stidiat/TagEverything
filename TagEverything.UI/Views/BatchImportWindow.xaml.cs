using System.IO;
using System.Windows;

namespace TagEverything.UI.Views;

public sealed record BatchImportOptions(IReadOnlyList<string> Tags, bool ReviewEach);

public partial class BatchImportWindow : Window
{
    public BatchImportOptions Options { get; private set; } = new([], false);
    public BatchImportWindow(IReadOnlyList<string> paths)
    {
        InitializeComponent();
        SummaryText.Text = $"导入 {paths.Count} 个文件";
        FilesList.ItemsSource = paths.Select(Path.GetFileName).ToList();
    }
    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        var tags = TagsInput.Text.Split([' ', ',', '，', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        Options = new(tags, ReviewEachBox.IsChecked == true);
        DialogResult = true;
    }
}
