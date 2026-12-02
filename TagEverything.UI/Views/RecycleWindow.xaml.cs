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
    private int _totalFiles;
    private RecycleSortField _sortField = RecycleSortField.DeletedAt;
    private bool _sortDescending = true;
    public bool Changed { get; private set; }
    public RecycleWindow() => InitializeComponent();
    private async void Window_Loaded(object sender, RoutedEventArgs e) => await ReloadAsync();
    private async Task ReloadAsync(string? result = null)
    {
        SetBusy(true);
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
            _totalFiles = page.TotalFiles;
            PageText.Text = $"{_page}/{_pages} 页 · 共 {page.TotalFiles} 个文件";
            PreviousButton.IsEnabled = _page > 1; NextButton.IsEnabled = _page < _pages;
            StatusText.Text = result ?? (page.TotalFiles == 0 ? "回收站为空。" : "选择文件进行恢复，按住 Ctrl 或 Shift 可多选，文件标签会一并恢复。");
        }
        catch (OperationCanceledException) { StatusText.Text = "已取消加载。"; }
        catch (Exception ex) { StatusText.Text = ex.Message; }
        finally { SetBusy(false); if (_closeRequested) Close(); }
    }
    private void SetBusy(bool busy)
    {
        _busy = busy;
        DeletedList.IsEnabled = !busy;
        RestoreButton.IsEnabled = !busy && DeletedList.SelectedItem != null;
        EmptyButton.IsEnabled = !busy && _totalFiles > 0;
        PreviousButton.IsEnabled = !busy && _page > 1;
        NextButton.IsEnabled = !busy && _page < _pages;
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
        SetBusy(true);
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
        finally { SetBusy(false); }
        if (_closeRequested) { Close(); return; }
        var result = $"已恢复 {restored} 个文件。";
        if (errors.Count > 0) result += $" {errors.Count} 个文件恢复失败，仍保留在回收站。";
        if (cancelled) result += " 已取消后续恢复。";
        await ReloadAsync(result);
        if (errors.Count > 0) PromptWindow.ShowWarning(string.Join(Environment.NewLine, errors), "部分文件恢复失败", this);
    }
    private async void Empty_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _totalFiles == 0) return;
        SetBusy(true);
        var reload = false;
        var workActive = false;
        string? result = null;
        string? error = null;
        try
        {
            var batches = await Task.Run(() => _operations.ListDeletedAsync(_root, _stop.Token));
            var count = batches.Sum(b => b.Count);
            if (count == 0) { reload = true; return; }
            if (!PromptWindow.ConfirmDelete($"确定要清空回收站中的全部 {count} 个文件吗？\n\n" +
                "这些文件及其回收记录、预览和标签信息将被永久删除，无法恢复。此操作覆盖回收站的所有分页。",
                "确认清空回收站", "清空回收站", this)) return;
            reload = true;
            Changed = true;
            StatusText.Text = "正在清空回收站…";
            workActive = true;
            var progress = new Progress<OperationProgress>(p => { if (workActive) StatusText.Text = p.Stage; });
            var cleared = await Task.Run(() => _operations.EmptyRecycleBinAsync(_root,
                batches.Select(b => b.Id).ToArray(), progress, _stop.Token));
            _page = 1;
            result = $"已清除 {cleared} 个文件。";
        }
        catch (OperationCanceledException) { result = "已取消后续清空，尚未清除的项目仍保留在回收站。"; }
        catch (Exception ex) { reload = true; result = "清空未完成，尚未清除的项目仍保留在回收站。"; error = ex.Message; }
        finally
        {
            workActive = false;
            SetBusy(false);
            if (_closeRequested) Close();
            else if (reload) await ReloadAsync(result);
        }
        if (error != null && IsVisible) PromptWindow.ShowError(error, "清空回收站失败", this);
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
