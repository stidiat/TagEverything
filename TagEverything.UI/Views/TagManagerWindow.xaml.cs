using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using TagEverything.Core.Services;

namespace TagEverything.UI.Views;

public partial class TagManagerWindow : Window
{
    private readonly string _root = App.Settings.Current.LibraryPath;
    private bool _busy;
    public bool Changed { get; private set; }
    private TagEditSession? _session;
    public string ResolveFilterName(string name) => _session?.Resolve(name) ?? name;
    public TagManagerWindow() => InitializeComponent();
    private async void Window_Loaded(object sender, RoutedEventArgs e) => await ReloadAsync();
    private async Task ReloadAsync()
    {
        try
        {
            var tags = await App.ServiceProvider.GetRequiredService<TagSummaryService>().ReadAsync(_root);
            _session ??= new(tags.Select(t => (t.Id, t.Name)));
            TagsList.ItemsSource = tags;
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }
    private void Selection_Changed(object sender, SelectionChangedEventArgs e)
    {
        RenameButton.IsEnabled = !_busy && TagsList.SelectedItem != null;
        if (TagsList.SelectedItem is TagCount tag) NewName.Text = tag.Name;
    }
    private async void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || TagsList.SelectedItem is not TagCount source) return;
        var name = NewName.Text.Trim(); _busy = true; RenameButton.IsEnabled = TagsList.IsEnabled = false;
        try
        {
            var result = await App.ServiceProvider.GetRequiredService<TagService>().RenameOrMergeAsync(_root, source.Id, name);
            _session!.Record(result); Changed = true;
            StatusText.Text = result.SourceId == result.TargetId ? "标签已重命名。" : "标签已合并，文件关联已保留。"; await ReloadAsync();
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
        finally { _busy = false; TagsList.IsEnabled = true; RenameButton.IsEnabled = TagsList.SelectedItem != null; }
    }
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    protected override void OnClosing(CancelEventArgs e) { if (_busy) e.Cancel = true; base.OnClosing(e); }
}
