using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TagEverything.Core.Data;
using TagEverything.Core.Models;
using TagEverything.Core.Services;
using TagEverything.UI.Views;

namespace TagEverything.UI.ViewModels
{
    public partial class TagSummary : ObservableObject
    {
        public int Id { get; set; }
        [ObservableProperty] private string _name = string.Empty;
        [ObservableProperty] private int _count;
    }

    public sealed class FileListUpdateEventArgs(bool preserveViewState) : EventArgs
    {
        public bool PreserveViewState { get; } = preserveViewState;
    }

    public partial class MainViewModel : ObservableObject, IDisposable
    {
        private const int PageSize = 100;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly LibraryMonitorService _monitorService;
        private readonly FileManagementService _fileManagementService;
        private readonly LibraryMaintenanceService _maintenance;
        private readonly TagSummaryService _tagSummaries;
        private readonly FileExtensionSummaryService _extensionSummaries;
        private CancellationTokenSource? _searchCts;
        private CancellationTokenSource? _loadCts;
        private CancellationTokenSource? _refreshCts;
        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(OpenSettingsCommand), nameof(OpenTagManagerCommand), nameof(OpenRecycleCommand), nameof(OpenLibraryDuplicatesCommand), nameof(RefreshCommand))]
        private bool _isReconciling;
        [ObservableProperty] private string _scanStatus = string.Empty;
        [ObservableProperty] private double _scanProgress;
        private bool _disposed;
        private sealed record CatalogView(string Root, string Text, string Tags, int Page, FileSortField Sort, bool Descending, FileSearchOptions Filters);
        private CatalogView? _loadedView;
        public FileSortField SortField { get; private set; } = FileSortField.AddedAt;
        public bool SortDescending { get; private set; } = true;
        public event EventHandler<FileListUpdateEventArgs>? FilesUpdating;
        public event EventHandler<FileListUpdateEventArgs>? FilesUpdated;

        public async Task SortFilesAsync(FileSortField field, bool descending)
        {
            SortField = field;
            SortDescending = descending;
            OnPropertyChanged(nameof(SortLabel));
            OnPropertyChanged(nameof(SortDescending));
            CurrentPage = 1;
            _searchCts?.Cancel();
            await LoadFilesAsync();
        }
        [ObservableProperty]
        private int _untrackedFilesCount;
        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(OpenSettingsCommand), nameof(OpenTagManagerCommand), nameof(OpenRecycleCommand), nameof(OpenLibraryDuplicatesCommand), nameof(RefreshCommand))]
        private bool _isImporting;
        [ObservableProperty]
        private int _failedImportsCount;
        [ObservableProperty]
        private string _importFailures = string.Empty;
        [ObservableProperty]
        private string _importStatus = string.Empty;
        [ObservableProperty]
        private double _importProgress;

        [ObservableProperty]
        private ObservableCollection<FileRecord> _files = new();

        [ObservableProperty]
        private ObservableCollection<string> _searchTags = new();

        [ObservableProperty]
        private ObservableCollection<TagSummary> _availableTags = new();

        [ObservableProperty]
        private ObservableCollection<TagSummary> _filteredAvailableTags = new();

        private string _searchQuery = string.Empty;
        public string SearchQuery
        {
            get => _searchQuery;
            set
            {
                if (SetProperty(ref _searchQuery, value))
                {
                    OnPropertyChanged(nameof(HasFilters));
                    CurrentPage = 1;
                    DebouncedSearchAsync();
                }
            }
        }

        [ObservableProperty]
        private FileRecord? _selectedFile;

        [ObservableProperty]
        private int _selectedFilesCount = 0;

        [ObservableProperty]
        private bool _isListView = false;

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(PreviousPageCommand), nameof(NextPageCommand))]
        private int _currentPage = 1;

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(NextPageCommand))]
        private int _totalPages = 1;

        [ObservableProperty]
        private int _totalFiles;

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(PreviousPageCommand), nameof(NextPageCommand), nameof(RefreshCommand))]
        private bool _isLoading;

        public bool HasFilters => SearchTags.Count > 0 || !string.IsNullOrWhiteSpace(SearchQuery) || _advancedFilters.HasFilters;
        private bool CanPreviousPage() => !IsLoading && CurrentPage > 1;
        private bool CanNextPage() => !IsLoading && CurrentPage < TotalPages;
        private bool CanRefresh() => !IsLoading && !IsImporting && !IsReconciling;
        private bool CanOpenSettings() => !IsImporting && !IsReconciling;

        [RelayCommand(CanExecute = nameof(CanRefresh))]
        private Task RefreshAsync() => ReconcileLibraryAsync();

        [RelayCommand]
        private void CancelScan() => _refreshCts?.Cancel();

        private async Task ReconcileLibraryAsync()
        {
            IsLoading = true;
            IsReconciling = true;
            ScanProgress = 0;
            ScanStatus = "准备检查文件变化";
            using var cancellation = new CancellationTokenSource();
            _refreshCts = cancellation;
            try
            {
                var progress = new Progress<LibraryScanProgress>(p =>
                {
                    if (_refreshCts != cancellation) return;
                    ScanStatus = p.Total == 0 ? p.Stage : $"{p.Stage} {p.Completed}/{p.Total} · {p.FileName}";
                    ScanProgress = p.Percent;
                });
                await _monitorService.ReconcileAsync(false, progress, cancellation.Token);
                UntrackedFilesCount = _monitorService.UntrackedFiles.Count;
                App.ServiceProvider.GetRequiredService<TagEverything.UI.Helpers.ShellPreviewService>().RefreshVisible();
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { ScanStatus = "已取消核对"; }
            catch (Exception ex) { if (!_disposed) PromptWindow.ShowError(ex.Message, "重新核对库失败"); }
            finally { _refreshCts = null; IsReconciling = false; await LoadFilesAsync(); }
        }

        [RelayCommand]
        private async Task ClearFiltersAsync()
        {
            SearchTags.Clear();
            SetFilters(new()); ExtensionFilter = "全部类型"; MinimumSizeMb = MaximumSizeMb = "";
            CreatedFrom = CreatedThrough = null; FilterError = "";
            SearchQuery = string.Empty;
            _searchCts?.Cancel();
            CurrentPage = 1;
            UpdateFilteredAvailableTags();
            await LoadFilesAsync();
        }
        public string PageStatus => TotalFiles == 0
            ? "0 个文件"
            : $"第 {CurrentPage} / {TotalPages} 页（共 {TotalFiles} 个文件）";

        public MainViewModel(
            IServiceScopeFactory scopeFactory,
            LibraryMonitorService monitorService,
            FileManagementService fileManagementService, LibraryMaintenanceService maintenance, TagSummaryService tagSummaries,
            FileExtensionSummaryService extensionSummaries)
        {
            _scopeFactory = scopeFactory;
            _monitorService = monitorService;
            UntrackedFilesCount = monitorService.UntrackedFiles.Count;
            _fileManagementService = fileManagementService;
            _tagSummaries = tagSummaries;
            _extensionSummaries = extensionSummaries;
            RestoreViewSettings();
            _maintenance = maintenance;
            _maintenance.Error += OnMonitoringError;
            _maintenance.Start(App.Settings.Current.LibraryPath);
            SearchTags.CollectionChanged += OnSearchTagsChanged;
            _monitorService.LibraryChanged += OnLibraryChanged;
            _monitorService.MonitoringError += OnMonitoringError;
            _ = LoadFilesAsync();
        }

        private async void DebouncedSearchAsync()
        {
            var cts = new CancellationTokenSource();
            var previousSearch = Interlocked.Exchange(ref _searchCts, cts);
            previousSearch?.Cancel();
            var token = cts.Token;

            try
            {
                // Wait for 300ms to debounce (allow IME to finish or user to stop typing)
                await Task.Delay(300, token);

                if (!token.IsCancellationRequested)
                {
                    await LoadFilesAsync();
                }
            }
            catch (TaskCanceledException)
            {
                // Ignored
            }
            finally
            {
                Interlocked.CompareExchange(ref _searchCts, null, cts);
                cts.Dispose();
            }
        }

        [RelayCommand]
        private void RemoveSearchTag(string tag)
        {
            if (SearchTags.Contains(tag))
            {
                SearchTags.Remove(tag);
                UpdateFilteredAvailableTags();
                _ = LoadFilesAsync(); // Re-trigger search
            }
        }

        public void UpdateFilteredAvailableTags()
        {
            App.Current.Dispatcher.Invoke(() =>
            {
                var selected = SearchTags.ToHashSet(StringComparer.OrdinalIgnoreCase);
                SynchronizeTags(FilteredAvailableTags, AvailableTags.Where(t => !selected.Contains(t.Name)).ToList());
            });
        }

        public async Task LoadFilesAsync()
        {
            if (_disposed) return;
            IsLoading = true;
            var cts = new CancellationTokenSource();
            var previousLoad = Interlocked.Exchange(ref _loadCts, cts);
            previousLoad?.Cancel();
            var token = cts.Token;

            var selectedTags = SearchTags.ToList();
            var searchQuery = SearchQuery;
            var requestedPage = Math.Max(1, CurrentPage);
            var root = App.Settings.Current.LibraryPath;
            var sortField = SortField;
            var sortDescending = SortDescending;
            var filters = _advancedFilters;

            try
            {
                using var scope = _scopeFactory.CreateScope();
                var dbContext = scope.ServiceProvider.GetRequiredService<LibraryDbContext>();

                var extensions = await _extensionSummaries.ReadAsync(root, token);
                var summaries = await _tagSummaries.ReadAsync(root, token);
                var statusCounts = await dbContext.Files.GroupBy(_ => 1)
                    .Select(g => new { Untagged = g.Count(f => !f.Tags.Any()), Missing = g.Count(f => f.IsMissing) })
                    .SingleOrDefaultAsync(token);

                var result = await new FileCatalogService().LoadPageAsync(dbContext, searchQuery, selectedTags, requestedPage, PageSize, token,
                    sortField, sortDescending, filters);
                var files = result.Files;
                var page = result.Page;
                var totalPages = result.TotalPages;
                var totalFiles = result.TotalFiles;
                token.ThrowIfCancellationRequested();

                await App.Current.Dispatcher.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested || _disposed) return;
                    UpdateAvailableExtensions(extensions);
                    UpdateAvailableTags(root, summaries);
                    UntaggedCount = statusCounts?.Untagged ?? 0;
                    MissingCount = statusCounts?.Missing ?? 0;

                    CurrentPage = page;
                    TotalPages = totalPages;
                    TotalFiles = totalFiles;
                    OnPropertyChanged(nameof(PageStatus));

                    var view = new CatalogView(root, searchQuery,
                        System.Text.Json.JsonSerializer.Serialize(selectedTags.OrderBy(t => t, StringComparer.OrdinalIgnoreCase)),
                        page, sortField, sortDescending, filters);
                    var preserve = _loadedView == view;
                    var selectedIds = preserve ? Files.Where(f => f.IsSelected).Select(f => f.Id).ToHashSet() : new HashSet<int>();
                    var selectedId = preserve ? SelectedFile?.Id : null;
                    var update = new FileListUpdateEventArgs(preserve);
                    FilesUpdating?.Invoke(this, update);
                    try
                    {
                        var existing = preserve ? Files.ToDictionary(f => f.Id) : new Dictionary<int, FileRecord>();
                        var incomingIds = files.Select(f => f.Id).ToHashSet();
                        for (var i = Files.Count - 1; i >= 0; i--)
                            if (!preserve || !incomingIds.Contains(Files[i].Id)) Files.RemoveAt(i);
                        for (var i = 0; i < files.Count; i++)
                        {
                            var fresh = files[i];
                            if (existing.TryGetValue(fresh.Id, out var retained))
                            {
                                retained.UpdateFrom(fresh);
                                var previousIndex = Files.IndexOf(retained);
                                if (previousIndex != i) Files.Move(previousIndex, i);
                            }
                            else Files.Insert(i, fresh);
                        }
                        foreach (var file in Files) file.IsSelected = selectedIds.Contains(file.Id);
                        SelectedFile = Files.FirstOrDefault(f => f.Id == selectedId);
                        SelectedFilesCount = Files.Count(f => f.IsSelected);
                        _loadedView = view;
                    }
                    finally { FilesUpdated?.Invoke(this, update); }

                    UpdateFilteredAvailableTags();
                });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // A newer search or refresh superseded this load.
            }
            catch (Exception ex)
            {
                await App.Current.Dispatcher.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested || _disposed) return;
                    PromptWindow.ShowError(ex.Message, "加载文件失败");
                });
            }
            finally
            {
                if (ReferenceEquals(Interlocked.CompareExchange(ref _loadCts, null, cts), cts))
                {
                    IsLoading = _refreshCts != null;
                }
                cts.Dispose();
            }
        }

        [RelayCommand(CanExecute = nameof(CanPreviousPage))]
        private async Task PreviousPageAsync()
        {
            if (CurrentPage <= 1) return;
            CurrentPage--;
            await LoadFilesAsync();
        }

        [RelayCommand(CanExecute = nameof(CanNextPage))]
        private async Task NextPageAsync()
        {
            if (CurrentPage >= TotalPages) return;
            CurrentPage++;
            await LoadFilesAsync();
        }

        [RelayCommand(CanExecute = nameof(CanOpenSettings))]
        private async Task OpenSettingsAsync()
        {
            var settingsWindow = new SettingsWindow
            {
                Owner = Application.Current.MainWindow
            };
            
            settingsWindow.ShowDialog();
            
            if (settingsWindow.PathChanged)
            {
                _loadedView = null;
                await ClearFiltersAsync();
            }
            else if (settingsWindow.LibraryUpdated)
            {
                UntrackedFilesCount = _monitorService.UntrackedFiles.Count;
                await LoadFilesAsync();
            }
        }

        [RelayCommand(CanExecute = nameof(CanOpenSettings))]
        private async Task OpenRecycleAsync()
        {
            var window = new RecycleWindow { Owner = Application.Current.MainWindow };
            window.ShowDialog();
            if (window.Changed)
            {
                _monitorService.RequestRefresh();
                await LoadFilesAsync();
            }
        }

        [RelayCommand(CanExecute = nameof(CanOpenSettings))]
        private async Task OpenLibraryDuplicatesAsync()
        {
            var window = new LibraryDuplicatesWindow { Owner = Application.Current.MainWindow };
            window.ShowDialog();
            if (window.Changed)
            {
                _monitorService.RequestRefresh();
                await LoadFilesAsync();
            }
        }

        [RelayCommand]
        private void PreviewFile(FileRecord? record)
        {
            if (record == null) return;
            var root = App.Settings.Current.LibraryPath;
            var files = Files.ToList();
            var index = files.FindIndex(f => f.Id == record.Id);
            var view = _loadedView;
            var window = view != null && index >= 0 && view.Root == root
                ? CreateResultsPreview(record, view, files, index)
                : new QuickPreviewWindow(record, root);
            window.Owner = Application.Current.MainWindow;
            window.ShowDialog();
        }

        private QuickPreviewWindow CreateResultsPreview(FileRecord record, CatalogView view, IReadOnlyList<FileRecord> files, int index)
        {
            var tags = System.Text.Json.JsonSerializer.Deserialize<string[]>(view.Tags)!;
            var pages = new Dictionary<int, IReadOnlyList<FileRecord>> { [view.Page] = files };
            return new QuickPreviewWindow(record, view.Root, (view.Page - 1) * PageSize + index, TotalFiles, async (position, token) =>
            {
                var page = position / PageSize + 1;
                if (!pages.TryGetValue(page, out var records))
                {
                    var result = await Task.Run(async () =>
                    {
                        await using var db = new LibraryDbContext(view.Root);
                        return await new FileCatalogService().LoadPageAsync(db, view.Text, tags, page, PageSize, token,
                            view.Sort, view.Descending, view.Filters);
                    }, token);
                    if (result.Page != page) return null;
                    pages[page] = records = result.Files;
                }
                return records.ElementAtOrDefault(position % PageSize);
            });
        }

        [RelayCommand]
        private void OpenFile(FileRecord record)
        {
            if (record == null) return;
            if (record.IsMissing)
            {
                PromptWindow.ShowWarning("文件缺失。可以通过右键菜单重新关联。", "打开失败");
                return;
            }

            try
            {
                var fullPath = _fileManagementService.GetLibraryFilePath(record.RelativePath);
                if (!File.Exists(fullPath))
                {
                    PromptWindow.ShowWarning("文件已不存在。", "打开失败");
                    return;
                }

                Process.Start(new ProcessStartInfo(fullPath) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                PromptWindow.ShowError(ex.Message, "打开失败");
            }
        }

        private static bool CanRevealFile(FileRecord? record) => record is { IsMissing: false };

        [RelayCommand(CanExecute = nameof(CanRevealFile))]
        private void RevealFile(FileRecord? record)
        {
            if (record == null || record.IsMissing) return;
            try
            {
                var path = _fileManagementService.GetLibraryFilePath(record.RelativePath);
                if (!File.Exists(path))
                {
                    PromptWindow.ShowWarning("文件已不存在。", "无法定位文件");
                    return;
                }
                var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                Process.Start(new ProcessStartInfo(explorer, $"/select,\"{path}\"") { UseShellExecute = false });
            }
            catch (Exception ex) { PromptWindow.ShowError(ex.Message, "无法定位文件"); }
        }

        [RelayCommand]
        private void CopyFilePath(FileRecord? record)
        {
            if (record == null) return;
            try { Clipboard.SetText(_fileManagementService.GetLibraryFilePath(record.RelativePath)); }
            catch (Exception ex) { PromptWindow.ShowError(ex.Message, "无法复制路径"); }
        }

        private static bool CanRelinkFile(FileRecord? record) => record?.IsMissing == true;

        [RelayCommand(CanExecute = nameof(CanRelinkFile))]
        private async Task RelinkFileAsync(FileRecord? record)
        {
            if (record?.IsMissing != true) return;
            var root = App.Settings.Current.LibraryPath;
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择库内与原文件内容相同的文件",
                InitialDirectory = root
            };
            if (dialog.ShowDialog(Application.Current.MainWindow) != true) return;
            try
            {
                await App.ServiceProvider.GetRequiredService<LibraryOperationsService>().RelinkAsync(root, record.Id, dialog.FileName);
                _monitorService.RequestRefresh();
            }
            catch (Exception ex)
            {
                PromptWindow.ShowError(ex.Message, "重新关联失败");
            }
            await LoadFilesAsync();
        }

        [RelayCommand]
        private async Task EditTagsAsync(FileRecord record)
        {
            if (record == null) return;

            var editWindow = new TagEditWindow(record)
            {
                Owner = Application.Current.MainWindow
            };
            editWindow.ShowDialog();
            await LoadFilesAsync();
        }

        [RelayCommand]
        private async Task EditMultipleTagsAsync(object param)
        {
            try
            {
                var files = param as IEnumerable<FileRecord> ?? Files.Where(f => f.IsSelected);
                var selectedList = files.ToList();

                if (!selectedList.Any()) return;

                var editWindow = new BatchTagEditWindow(selectedList)
                {
                    Owner = Application.Current.MainWindow
                };

                if (editWindow.ShowDialog() == true)
                {
                    using var scope = _scopeFactory.CreateScope();
                    var dbContext = scope.ServiceProvider.GetRequiredService<LibraryDbContext>();

                    var tagsToAdd = editWindow.TagsToAdd.ToList();
                    var tagsToRemove = editWindow.CommonTags.Where(t => t.IsMarkedForRemoval).Select(t => t.Name).ToList();

                    var fileIds = selectedList.Select(f => f.Id).ToList();
                    var dbFiles = await dbContext.Files.Include(f => f.Tags).Where(f => fileIds.Contains(f.Id)).ToListAsync();

                    using var writeLease = await LibraryWriteLock.AcquireAsync(App.Settings.Current.LibraryPath);
                    await new TagService().ApplyAsync(dbContext, dbFiles, tagsToAdd, tagsToRemove);
                    await dbContext.SaveChangesAsync();
                    await LoadFilesAsync();
                }
            }
            catch (Exception ex)
            {
                PromptWindow.ShowError(ex.Message, "批量修改标签失败");
            }
        }

        [RelayCommand]
        private async Task DeleteFileAsync(FileRecord record)
        {
            if (record == null) return;

            var prompt = record.IsMissing
                ? $"缺失文件「{record.OriginalName}」的记录及其标签关联将被移除。"
                : $"文件「{record.OriginalName}」将移至回收站，30 天内可恢复文件和标签。";
            if (PromptWindow.ConfirmDelete(prompt,
                record.IsMissing ? "移除缺失记录" : "确认删除",
                record.IsMissing ? "移除记录" : "移至回收站"))
            {
                try
                {
                    await DeleteRecordsAsync(new[] { record });
                }
                catch (Exception ex)
                {
                    PromptWindow.ShowError(ex.Message, "删除失败");
                    await LoadFilesAsync();
                }
            }
        }
        [RelayCommand]
        private async Task DeleteMultipleFilesAsync(object param)
        {
            IEnumerable<FileRecord>? records = null;
            if (param is IEnumerable<FileRecord> collection)
            {
                // Card view passes the complete Files collection; DataGrid passes only
                // SelectedItems can be supplied independently of the card selection.
                records = ReferenceEquals(param, Files)
                    ? collection.Where(f => f.IsSelected).ToList()
                    : collection.ToList();
            }

            if (records == null || !records.Any()) return;

            var recordList = records.ToList();
            var count = recordList.Count;

            var missing = recordList.Count(f => f.IsMissing);
            if (PromptWindow.ConfirmDelete(
                $"确定要移除这 {count} 条记录吗？\n其中 {count - missing} 个文件将移至回收站，{missing} 条缺失记录将移除标签关联。30 天内可恢复。",
                "确认批量删除", missing == count ? "移除记录" : "确认删除"))
            {
                try
                {
                    await DeleteRecordsAsync(recordList);
                }
                catch (Exception ex)
                {
                    PromptWindow.ShowError(ex.Message, "批量删除失败");
                    await LoadFilesAsync();
                }
            }
        }

        private async Task DeleteRecordsAsync(IReadOnlyCollection<FileRecord> records)
        {
            await App.ServiceProvider.GetRequiredService<LibraryOperationsService>()
                .DeleteAsync(App.Settings.Current.LibraryPath, records);
            await LoadFilesAsync();
        }
        private void OnSearchTagsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            CurrentPage = 1;
            OnPropertyChanged(nameof(HasFilters));
        }

        private void OnLibraryChanged(object? sender, EventArgs e)
        {
            if (_disposed) return;
            App.Current.Dispatcher.InvokeAsync(async () =>
            {
                UntrackedFilesCount = _monitorService.UntrackedFiles.Count;
                await LoadFilesAsync();
            });
        }

        private void OnMonitoringError(object? sender, LibraryMonitorErrorEventArgs e)
        {
            if (_disposed) return;
            App.Current.Dispatcher.InvokeAsync(() =>
            {
                if (!_disposed)
                    PromptWindow.ShowWarning($"{e.Operation}失败：{e.Exception.Message}", "库监控错误");
            });
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            SearchTags.CollectionChanged -= OnSearchTagsChanged;
            _monitorService.LibraryChanged -= OnLibraryChanged;
            _monitorService.MonitoringError -= OnMonitoringError;
            _maintenance.Error -= OnMonitoringError;
            _searchCts?.Cancel();
            _loadCts?.Cancel();
            _refreshCts?.Cancel();
        }
    }
}
