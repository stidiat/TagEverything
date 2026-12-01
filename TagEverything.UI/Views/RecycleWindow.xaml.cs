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
    private bool _closeRequested;
    private int _page = 1;
    private int _pages = 1;
    private RecycleSortField _sortField = RecycleSortField.DeletedAt;
    private bool _sortDescending = true;
    public bool Changed { get; private set; }
    public RecycleWindow() => InitializeComponent();
    private async void Window_Loaded(object sender, RoutedEventArgs e) => await ReloadAsync();
    private async Task ReloadAsync(string? result = null)
    {
        _busy = true; RestoreButton.IsEnabled = false;
        try
        {
            var page = await Task.Run(() => _operations.ListDeletedFilesPageAsync(_root, _page, 50, _stop.Token, _sortField, _sortDescending));
            DeletedList.ItemsSource = page.Files;
            // DataGrid resets header directions when ItemsSource changes; restore the global sort indicator afterwards.
            var sortPath = _sortField switch
            {
                RecycleSortField.Name => nameof(RecycledFile.OriginalName),
                RecycleSortField.OriginalPath => nameof(RecycledFile.RelativePath),
                RecycleSortField.Size => nameof(RecycledFile.Size),
                RecycleSortField.ExpiresAt => nameof(RecycledFile.ExpiresAt),
                _ => nameof(RecycledFile.DeletedAtUtc)
            };
            foreach (var column in DeletedList.Columns)
                column.SortDirection = column.SortMemberPath == sortPath
                    ? (_sortDescending ? ListSortDirection.Descending : ListSortDirection.Ascending) : null;
            _page = page.Page; _pages = page.TotalPages;
            PageText.Text = $"{_page}/{_pages} 页 · 共 {page.TotalFiles} 个文件";
            PreviousButton.IsEnabled = _page > 1; NextButton.IsEnabled = _page < _pages;
            StatusText.Text = result ?? (page.TotalFiles == 0 ? "回收站为空。" : "选择文件进行恢复，按住 Ctrl 或 Shift 可多选，文件标签会一并恢复。");
        }
        catch (OperationCanceledException) { StatusText.Text = "已取消加载。"; }
        catch (Exception ex) { StatusText.Text = ex.Message; }
        finally { _busy = false; if (_closeRequested) Close(); }
    }
    private void Selection_Changed(object sender, SelectionChangedEventArgs e) => RestoreButton.IsEnabled = !_busy && DeletedList.SelectedItem != null;
    private async void DeletedList_Sorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        if (_busy) return;
        var field = e.Column.SortMemberPath switch
        {
            nameof(RecycledFile.OriginalName) => RecycleSortField.Name,
            nameof(RecycledFile.RelativePath) => RecycleSortField.OriginalPath,
            nameof(RecycledFile.Size) => RecycleSortField.Size,
            nameof(RecycledFile.DeletedAtUtc) => RecycleSortField.DeletedAt,
            nameof(RecycledFile.ExpiresAt) => RecycleSortField.ExpiresAt,
            _ => (RecycleSortField?)null
        };
        if (!field.HasValue) return;
        _sortField = field.Value;
        _sortDescending = e.Column.SortDirection == ListSortDirection.Ascending;
        _page = 1;
        await ReloadAsync();
    }
    private async void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || DeletedList.SelectedItems.Count == 0) return;
        var selected = DeletedList.SelectedItems.Cast<RecycledFile>().ToList();
        _busy = true; RestoreButton.IsEnabled = false; DeletedList.IsEnabled = false;
        PreviousButton.IsEnabled = NextButton.IsEnabled = false;
        var restored = 0;
        var errors = new List<string>();
        var cancelled = false;
        try
        {
            foreach (var file in selected)
            {
                _stop.Token.ThrowIfCancellationRequested();
                StatusText.Text = $"正在恢复 {restored + errors.Count + 1}/{selected.Count}：{file.OriginalName}";
                try
                {
                    await Task.Run(() => _operations.RestoreDeletedFilesAsync(_root, file.BatchId, [file.RecordId], _stop.Token));
                    restored++;
                    Changed = true;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { errors.Add($"{file.OriginalName}：{ex.Message}"); }
            }
        }
        catch (OperationCanceledException) { cancelled = true; }
        finally { _busy = false; DeletedList.IsEnabled = true; }
        if (_closeRequested) { Close(); return; }
        var result = $"已恢复 {restored} 个文件。";
        if (errors.Count > 0) result += $" {errors.Count} 个文件恢复失败，仍保留在回收站。";
        if (cancelled) result += " 已取消后续恢复。";
        await ReloadAsync(result);
        if (errors.Count > 0) PromptWindow.ShowWarning(string.Join(Environment.NewLine, errors), "部分文件恢复失败", this);
    }
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private async void Previous_Click(object sender, RoutedEventArgs e) { if (!_busy && _page > 1) { _page--; await ReloadAsync(); } }
    private async void Next_Click(object sender, RoutedEventArgs e) { if (!_busy && _page < _pages) { _page++; await ReloadAsync(); } }
    protected override void OnClosing(CancelEventArgs e)
    {
        if (_busy) { _closeRequested = true; _stop.Cancel(); e.Cancel = true; }
        base.OnClosing(e);
    }
    protected override void OnClosed(EventArgs e) { _stop.Dispose(); base.OnClosed(e); }
}
