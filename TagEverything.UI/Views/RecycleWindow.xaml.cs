using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using TagEverything.Core.Services;

namespace TagEverything.UI.Views;

public partial class RecycleWindow : Window
{
    private readonly string _root = App.Settings.Current.LibraryPath;
    private readonly LibraryOperationsService _operations = App.ServiceProvider.GetRequiredService<LibraryOperationsService>();
    private readonly CancellationTokenSource _stop = new();
    private bool _busy;
    private int _page = 1;
    private int _pages = 1;
    public bool Changed { get; private set; }
    public RecycleWindow() => InitializeComponent();
    private async void Window_Loaded(object sender, RoutedEventArgs e) => await ReloadAsync();
    private async Task ReloadAsync()
    {
        _busy = true; RestoreButton.IsEnabled = false;
        try
        {
            var page = await Task.Run(() => _operations.ListDeletedPageAsync(_root, _page, 50, _stop.Token));
            DeletedList.ItemsSource = page.Batches;
            _page = page.Page; _pages = page.TotalPages;
            PageText.Text = $"{_page}/{_pages} 页 · 共 {page.TotalBatches} 批";
            PreviousButton.IsEnabled = _page > 1; NextButton.IsEnabled = _page < _pages;
            StatusText.Text = page.TotalBatches == 0 ? "回收区为空。" : "选择一批文件，可同时恢复文件记录和标签。";
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
        finally { _busy = false; }
    }
    private void Selection_Changed(object sender, SelectionChangedEventArgs e) => RestoreButton.IsEnabled = !_busy && DeletedList.SelectedItem != null;
    private async void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || DeletedList.SelectedItem is not RecycledBatch batch) return;
        _busy = true; RestoreButton.IsEnabled = false; DeletedList.IsEnabled = false;
        StatusText.Text = "正在恢复文件和标签…";
        try { await _operations.RestoreDeletedAsync(_root, batch.Id, _stop.Token); Changed = true; }
        catch (OperationCanceledException) { StatusText.Text = "已取消恢复。"; }
        catch (Exception ex) { PromptWindow.ShowError(ex.Message, "恢复失败", this); }
        finally { _busy = false; DeletedList.IsEnabled = true; }
        await ReloadAsync();
    }
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private async void Previous_Click(object sender, RoutedEventArgs e) { if (!_busy && _page > 1) { _page--; await ReloadAsync(); } }
    private async void Next_Click(object sender, RoutedEventArgs e) { if (!_busy && _page < _pages) { _page++; await ReloadAsync(); } }
    protected override void OnClosing(CancelEventArgs e)
    {
        if (_busy) { _stop.Cancel(); e.Cancel = true; }
        base.OnClosing(e);
    }
    protected override void OnClosed(EventArgs e) { _stop.Dispose(); base.OnClosed(e); }
}
