using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Microsoft.Extensions.DependencyInjection;
using TagEverything.Core.Services;
using TagEverything.Core.Models;
using TagEverything.UI.ViewModels;
using TagEverything.UI.Views;
using TagEverything.UI.Controls;

namespace TagEverything.UI
{
    public partial class MainWindow : Window
    {
        private readonly MainViewModel _viewModel;
        private readonly DuplicateDetectionService _duplicateDetectionService;

        private CancellationTokenSource? _importCts;
        private readonly Queue<(List<string> Paths, bool Register, BatchImportOptions? Options, bool ExpandFolders)> _pendingImports = new();
        private readonly List<ImportQueueFailure> _failedImports = new();
        private bool _closed;
        private bool _isDragging = false;
        private Point _startPoint;
        private Point _selectionStartInContent;
        private bool _selectionStarted;
        private ScrollViewer? _selectionViewer;
        private readonly List<(FileRecord File, Rect Bounds)> _selectionItems = new();
        private readonly DispatcherTimer _selectionScrollTimer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(40) };
        private bool _updatingFiles;
        private long _viewUpdateVersion;
        private (double X, double Y) _tileOffset;
        private (double X, double Y) _gridOffset;

        public MainWindow(
            MainViewModel viewModel,
            DuplicateDetectionService duplicateDetectionService)
        {
            InitializeComponent();
            _viewModel = viewModel;
            _duplicateDetectionService = duplicateDetectionService;
            DataContext = _viewModel;
            UpdateSortIndicator();
            _viewModel.FilesUpdating += OnFilesUpdating;
            _viewModel.FilesUpdated += OnFilesUpdated;
            Deactivated += (_, _) => EndDrag();
            _viewModel.PropertyChanged += ViewModel_PropertyChanged;
            _selectionScrollTimer.Tick += SelectionScrollTimer_Tick;

            this.DragEnter += (s, e) => {
                if (e.Data.GetDataPresent(DataFormats.FileDrop)) DropOverlay.Visibility = Visibility.Visible;
            };
            this.DragLeave += (s, e) => DropOverlay.Visibility = Visibility.Collapsed;
        }

        protected override void OnClosed(EventArgs e)
        {
            EndDrag();
            _closed = true;
            _importCts?.Cancel();
            try { _viewModel.SaveViewSettings(); } catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("无法保存视图设置：" + ex.Message); }
            _viewModel.Dispose();
            _viewModel.FilesUpdating -= OnFilesUpdating;
            _viewModel.FilesUpdated -= OnFilesUpdated;
            _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
            base.OnClosed(e);
        }

        private void Files_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && _isDragging) { EndDrag(); e.Handled = true; return; }
            if (e.Key != Key.Space || e.IsRepeat || Keyboard.Modifiers != ModifierKeys.None || _viewModel.SelectedFilesCount != 1) return;
            var selected = sender is DataGrid grid ? grid.SelectedItem as FileRecord : (sender as ListBox)?.SelectedItem as FileRecord;
            if (selected == null) return;
            e.Handled = true;
            _viewModel.PreviewFileCommand.Execute(selected);
        }

        private void ListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_updatingFiles) return;
            if (!_viewModel.IsListView)
            {
                foreach (FileRecord file in e.RemovedItems) file.IsSelected = false;
                foreach (FileRecord file in e.AddedItems) file.IsSelected = true;
                // Sync View Model SelectedFilesCount with actual selected items count
                _viewModel.SelectedFilesCount = _viewModel.Files.Count(f => f.IsSelected);
            }
        }

        private void DataGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_updatingFiles) return;
            if (_viewModel.IsListView)
            {
                foreach (FileRecord file in e.RemovedItems) file.IsSelected = false;
                foreach (FileRecord file in e.AddedItems) file.IsSelected = true;
                _viewModel.SelectedFile = FilesDataGrid.SelectedItem as FileRecord;
                _viewModel.SelectedFilesCount = FilesDataGrid.SelectedItems.Count;
            }
        }

        private void ToggleFilters_Click(object sender, RoutedEventArgs e) => AdvancedFilters.IsExpanded = !AdvancedFilters.IsExpanded;

        private void ShowMenu_Click(object sender, RoutedEventArgs e)
        {
            var button = (Button)sender;
            var menu = button.ContextMenu;
            menu.PlacementTarget = button;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
        }

        private async void Sort_Click(object sender, RoutedEventArgs e)
        {
            var key = (string)((MenuItem)sender).Tag;
            var field = _viewModel.SortField;
            var descending = _viewModel.SortDescending;
            if (key is "Ascending" or "Descending") descending = key == "Descending";
            else if (Enum.TryParse<FileSortField>(key, out var next))
            {
                if (field == next) descending = !descending;
                field = next;
            }
            await _viewModel.SortFilesAsync(field, descending);
        }

        private void UpdateSortIndicator()
        {
            var direction = _viewModel.SortDescending ? "Descending" : "Ascending";
            var field = _viewModel.SortField.ToString();
            foreach (var item in SortButton.ContextMenu.Items.OfType<MenuItem>())
                item.IsChecked = item.Tag is string key && (key == field || key == direction);

            var path = _viewModel.SortField switch
            {
                FileSortField.Name => nameof(FileRecord.OriginalName), FileSortField.Size => nameof(FileRecord.Size),
                FileSortField.FileType => nameof(FileRecord.FileType), FileSortField.CreationTime => nameof(FileRecord.FileCreationTime), _ => ""
            };
            foreach (var column in FilesDataGrid.Columns)
                column.SortDirection = path.Length > 0 && column.SortMemberPath == path
                    ? (_viewModel.SortDescending ? ListSortDirection.Descending : ListSortDirection.Ascending) : null;
        }

        private async void DataGrid_Sorting(object sender, DataGridSortingEventArgs e)
        {
            e.Handled = true;
            var field = e.Column.SortMemberPath switch
            {
                nameof(FileRecord.OriginalName) => FileSortField.Name,
                nameof(FileRecord.Size) => FileSortField.Size,
                nameof(FileRecord.FileType) => FileSortField.FileType,
                nameof(FileRecord.FileCreationTime) => FileSortField.CreationTime,
                _ => (FileSortField?)null
            };
            if (!field.HasValue) return;
            var descending = e.Column.SortDirection == ListSortDirection.Ascending;
            await _viewModel.SortFilesAsync(field.Value, descending);
        }

        private void OnFilesUpdating(object? sender, FileListUpdateEventArgs e)
        {
            EndDrag();
            _updatingFiles = true;
            _viewUpdateVersion++;
            var tile = FindScrollViewer(FilesListBox);
            var grid = FindScrollViewer(FilesDataGrid);
            _tileOffset = e.PreserveViewState ? (tile?.HorizontalOffset ?? 0, tile?.VerticalOffset ?? 0) : (0, 0);
            _gridOffset = e.PreserveViewState ? (grid?.HorizontalOffset ?? 0, grid?.VerticalOffset ?? 0) : (0, 0);
        }

        private void OnFilesUpdated(object? sender, FileListUpdateEventArgs e)
        {
            SyncSelection();
            var version = _viewUpdateVersion;
            var tileOffset = _tileOffset;
            var gridOffset = _gridOffset;
            Dispatcher.InvokeAsync(() =>
            {
                if (_closed || version != _viewUpdateVersion) return;
                UpdateLayout();
                RestoreOffset(FindScrollViewer(FilesListBox), tileOffset);
                RestoreOffset(FindScrollViewer(FilesDataGrid), gridOffset);
            }, DispatcherPriority.Loaded);
        }

        private void SyncSelection()
        {
            _updatingFiles = true;
            try
            {
                var selected = _viewModel.Files.Where(f => f.IsSelected).ToList();
                foreach (var item in FilesListBox.SelectedItems.Cast<FileRecord>().Except(selected).ToList()) FilesListBox.SelectedItems.Remove(item);
                foreach (var item in FilesDataGrid.SelectedItems.Cast<FileRecord>().Except(selected).ToList()) FilesDataGrid.SelectedItems.Remove(item);
                foreach (var item in selected)
                {
                    if (!FilesListBox.SelectedItems.Contains(item)) FilesListBox.SelectedItems.Add(item);
                    if (!FilesDataGrid.SelectedItems.Contains(item)) FilesDataGrid.SelectedItems.Add(item);
                }
            }
            finally { _updatingFiles = false; }
        }

        private static void RestoreOffset(ScrollViewer? viewer, (double X, double Y) offset)
        {
            viewer?.ScrollToHorizontalOffset(offset.X);
            viewer?.ScrollToVerticalOffset(offset.Y);
        }

        private static ScrollViewer? FindScrollViewer(DependencyObject parent)
        {
            if (parent is ScrollViewer viewer) return viewer;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var found = FindScrollViewer(VisualTreeHelper.GetChild(parent, i));
                if (found != null) return found;
            }
            return null;
        }

        private async void Window_Drop(object sender, DragEventArgs e)
        {
            DropOverlay.Visibility = Visibility.Collapsed;
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                var files = (string[])e.Data.GetData(DataFormats.FileDrop);
                await RunImportsAsync(files, false, expandFolders: files.Any(System.IO.Directory.Exists));
            }
        }

        private async void ImportButton_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Multiselect = true,
                Title = "选择要导入的文件"
            };

            if (dialog.ShowDialog() == true)
            {
                await RunImportsAsync(dialog.FileNames, false);
            }
        }

        private async void ImportFolders_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFolderDialog { Multiselect = true, Title = "选择要导入的文件夹" };
            if (dialog.ShowDialog(this) == true)
                await RunImportsAsync(dialog.FolderNames, false, expandFolders: true);
        }

        private void MainScrollViewer_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            var element = e.OriginalSource as DependencyObject;
            while (element != null && element != MainGrid)
            {
                if (element is ListBoxItem or MaterialDesignThemes.Wpf.Card or DataGridRow or
                    System.Windows.Controls.Primitives.ScrollBar or System.Windows.Controls.Primitives.ButtonBase or System.Windows.Controls.Primitives.TextBoxBase)
                    return;
                element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
            }
            if (BeginDragSelection(e.GetPosition(SelectionCanvas))) e.Handled = true;
        }

        private Rect GetSelectionBounds()
        {
            var bounds = new Rect(0, 0, SelectionCanvas.ActualWidth, SelectionCanvas.ActualHeight);
            var viewer = FindScrollViewer(_viewModel.IsListView ? FilesDataGrid : FilesListBox);
            if (viewer?.Template?.FindName("PART_ScrollContentPresenter", viewer) is FrameworkElement viewport)
                bounds.Intersect(viewport.TransformToVisual(SelectionCanvas).TransformBounds(new Rect(0, 0, viewport.ActualWidth, viewport.ActualHeight)));
            return bounds;
        }

        private static Point ClampSelectionPoint(Point point, Rect bounds) => new(
            Math.Clamp(point.X, bounds.Left, bounds.Right), Math.Clamp(point.Y, bounds.Top, bounds.Bottom));

        private bool BeginDragSelection(Point point)
        {
            EndDrag();
            var bounds = GetSelectionBounds();
            if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0 || !bounds.Contains(point)) return false;
            _selectionViewer = FindScrollViewer(_viewModel.IsListView ? FilesDataGrid : FilesListBox);
            if (_selectionViewer == null) return false;
            BuildSelectionItemBounds();
            FilesListBox.UnselectAll(); FilesDataGrid.UnselectAll();
            foreach (var file in _viewModel.Files) file.IsSelected = false;
            _viewModel.SelectedFile = null; _viewModel.SelectedFilesCount = 0;
            _startPoint = point;
            _selectionStartInContent = new Point(point.X, point.Y + _selectionViewer.VerticalOffset);
            _selectionStarted = false;
            SelectionCanvas.Clip = new RectangleGeometry(bounds);
            SelectionBox.Width = SelectionBox.Height = 0;
            SelectionBox.Visibility = Visibility.Collapsed;
            if (_viewModel.IsListView) FilesDataGrid.Focus(); else FilesListBox.Focus();
            _isDragging = MainGrid.CaptureMouse();
            return _isDragging;
        }

        private void MainScrollViewer_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (_isDragging && e.LeftButton == MouseButtonState.Pressed)
            {
                UpdateDragSelection(e.GetPosition(SelectionCanvas));
                e.Handled = true;
            }
            else if (_isDragging && e.LeftButton == MouseButtonState.Released)
            {
                EndDrag();
            }
        }

        private void UpdateDragSelection(Point point)
        {
            if (!_isDragging) return;
            var bounds = GetSelectionBounds();
            if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0) { EndDrag(); return; }
            if (!_selectionStarted && Math.Abs(point.X - _startPoint.X) <= 5 && Math.Abs(point.Y - _startPoint.Y) <= 5) return;
            _selectionStarted = true;
            var current = ClampSelectionPoint(point, bounds);
            var offset = _selectionViewer!.VerticalOffset;
            var contentRect = new Rect(_selectionStartInContent, new Point(current.X, current.Y + offset));
            var rect = contentRect;
            rect.Offset(0, -offset);
            rect.Intersect(bounds);
            SelectionCanvas.Clip = new RectangleGeometry(bounds);
            SelectionBox.Visibility = rect.IsEmpty ? Visibility.Collapsed : Visibility.Visible;
            if (!rect.IsEmpty)
            {
                Canvas.SetLeft(SelectionBox, rect.Left); Canvas.SetTop(SelectionBox, rect.Top);
                SelectionBox.Width = rect.Width; SelectionBox.Height = rect.Height;
            }
            UpdateSelection(contentRect);
            if (GetSelectionScrollDelta(point, bounds) != 0) _selectionScrollTimer.Start();
            else _selectionScrollTimer.Stop();
        }

        private double GetSelectionScrollDelta(Point point, Rect bounds)
        {
            if (_selectionViewer == null || bounds.IsEmpty || bounds.Height <= 0) return 0;
            var edge = Math.Min(40, bounds.Height / 4);
            double delta = 0;
            if (point.Y < bounds.Top + edge)
                delta = -Math.Clamp((bounds.Top + edge - point.Y) / edge, .15, 1) * 32;
            else if (point.Y > bounds.Bottom - edge)
                delta = Math.Clamp((point.Y - bounds.Bottom + edge) / edge, .15, 1) * 32;
            else if (point.X < bounds.Left + Math.Min(40, bounds.Width / 4)
                || point.X > bounds.Right - Math.Min(40, bounds.Width / 4))
            {
                // At either side, the upper/lower half scrolls up/down. Keep a neutral band at the center.
                var distance = point.Y - (bounds.Top + bounds.Height / 2);
                var neutral = Math.Min(20, bounds.Height / 8);
                if (Math.Abs(distance) > neutral)
                    delta = Math.Sign(distance) * Math.Clamp((Math.Abs(distance) - neutral) / (bounds.Height / 2 - neutral), .15, 1) * 32;
            }
            if (delta < 0 && _selectionViewer.VerticalOffset <= 0
                || delta > 0 && _selectionViewer.VerticalOffset >= _selectionViewer.ScrollableHeight) return 0;
            return delta;
        }

        private void SelectionScrollTimer_Tick(object? sender, EventArgs e)
        {
            if (!_isDragging || !MainGrid.IsMouseCaptured || Mouse.LeftButton != MouseButtonState.Pressed)
            {
                EndDrag();
                return;
            }
            ScrollDragSelection(Mouse.GetPosition(SelectionCanvas));
        }

        private void ScrollDragSelection(Point point)
        {
            if (!_isDragging || !_selectionStarted || _selectionViewer == null) return;
            var bounds = GetSelectionBounds();
            if (bounds.IsEmpty || bounds.Height <= 0) { EndDrag(); return; }
            var delta = GetSelectionScrollDelta(point, bounds);
            if (delta != 0)
            {
                _selectionViewer.ScrollToVerticalOffset(_selectionViewer.VerticalOffset + delta);
                _selectionViewer.UpdateLayout();
            }
            UpdateDragSelection(point);
        }

        private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MainViewModel.SortDescending)) UpdateSortIndicator();
            if (e.PropertyName == nameof(MainViewModel.IsListView))
            {
                EndDrag();
                SyncSelection();
            }
        }

        private void MainScrollViewer_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            EndDrag();
        }

        private void MainGrid_LostMouseCapture(object sender, MouseEventArgs e)
        {
            if (ReferenceEquals(e.OriginalSource, MainGrid)) EndDrag();
        }

        private void MainGrid_SizeChanged(object sender, SizeChangedEventArgs e) => EndDrag();

        private void FilesGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!e.WidthChanged || e.NewSize.Width <= 0) return;
            // The inspector still shows both fields when space is tight.
            FileTypeColumn.Visibility = e.NewSize.Width < 660 ? Visibility.Collapsed : Visibility.Visible;
            CreationColumn.Visibility = e.NewSize.Width < 555 ? Visibility.Collapsed : Visibility.Visible;
        }

        private void EndDrag()
        {
            _selectionScrollTimer.Stop();
            _selectionItems.Clear();
            _selectionViewer = null;
            _selectionStarted = false;
            if (_isDragging)
            {
                _isDragging = false;
                SelectionBox.Visibility = Visibility.Collapsed;
                SelectionBox.Width = SelectionBox.Height = 0;
                SelectionCanvas.Clip = null;
                if (MainGrid.IsMouseCaptured) MainGrid.ReleaseMouseCapture();
            }
        }

        private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T match) return match;
                if (FindVisualChild<T>(child) is T descendant) return descendant;
            }
            return null;
        }

        private void BuildSelectionItemBounds()
        {
            // Snapshot every item's content coordinates, including unrealized containers.
            // This keeps the original anchor stable while scrolling and allows shrinking the selection again.
            _selectionItems.Clear();
            var offset = _selectionViewer!.VerticalOffset;
            if (_viewModel.IsListView)
            {
                var row = FindVisualChild<DataGridRow>(FilesDataGrid);
                if (row == null) return;
                var index = FilesDataGrid.ItemContainerGenerator.IndexFromContainer(row);
                var origin = row.TranslatePoint(new Point(), SelectionCanvas);
                origin.Y += offset - index * FilesDataGrid.RowHeight;
                for (var i = 0; i < FilesDataGrid.Items.Count; i++)
                    if (FilesDataGrid.Items[i] is FileRecord file)
                        _selectionItems.Add((file, new Rect(origin.X, origin.Y + i * FilesDataGrid.RowHeight,
                            row.ActualWidth, FilesDataGrid.RowHeight)));
            }
            else if (FindVisualChild<VirtualizingTilePanel>(FilesListBox) is { } panel)
            {
                var margin = FindVisualChild<ListBoxItem>(FilesListBox)?.Margin ?? new Thickness(4);
                var transform = panel.TransformToVisual(SelectionCanvas);
                for (var i = 0; i < FilesListBox.Items.Count; i++)
                {
                    if (FilesListBox.Items[i] is not FileRecord file) continue;
                    var slot = panel.GetItemBounds(i);
                    var item = new Rect(slot.Left + margin.Left, slot.Top + margin.Top,
                        Math.Max(0, slot.Width - margin.Left - margin.Right), Math.Max(0, slot.Height - margin.Top - margin.Bottom));
                    var rect = transform.TransformBounds(item);
                    rect.Offset(0, offset);
                    _selectionItems.Add((file, rect));
                }
            }
        }

        private void UpdateSelection(Rect rect)
        {
            foreach (var (file, itemBounds) in _selectionItems)
            {
                var intersection = Rect.Intersect(rect, itemBounds);
                var selected = !intersection.IsEmpty && intersection.Width > 0 && intersection.Height > 0;
                if (_viewModel.IsListView)
                {
                    if (selected && !FilesDataGrid.SelectedItems.Contains(file)) FilesDataGrid.SelectedItems.Add(file);
                    else if (!selected && FilesDataGrid.SelectedItems.Contains(file)) FilesDataGrid.SelectedItems.Remove(file);
                }
                else
                {
                    if (selected && !FilesListBox.SelectedItems.Contains(file)) FilesListBox.SelectedItems.Add(file);
                    else if (!selected && FilesListBox.SelectedItems.Contains(file)) FilesListBox.SelectedItems.Remove(file);
                }
                file.IsSelected = selected;
            }
        }

        private Task RunImportsAsync(IEnumerable<string> paths, bool register, BatchImportOptions? options = null, bool expandFolders = false)
        {
            _pendingImports.Enqueue((paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), register, options, expandFolders));
            return ProcessImportsAsync();
        }

        private async Task ProcessImportsAsync()
        {
            if (_viewModel.IsImporting) return;
            _viewModel.IsImporting = true;
            _importCts = new CancellationTokenSource();
            var currentRun = _importCts;
            var root = App.Settings.Current.LibraryPath;
            var completed = 0;
            var skipped = 0;
            var failed = 0;
            try
            {
                while (_pendingImports.TryDequeue(out var batch))
                {
                    if (batch.Paths.Count == 0) continue;
                    FolderImportResult? discovery = null;
                    if (batch.ExpandFolders)
                    {
                        _viewModel.ImportStatus = "正在扫描文件夹…";
                        _viewModel.ImportProgress = 0;
                        discovery = await Task.Run(() => FolderImportDiscovery.Discover(batch.Paths, root, currentRun.Token), currentRun.Token);
                        currentRun.Token.ThrowIfCancellationRequested();
                        if (discovery.Paths.Count == 0)
                        {
                            PromptWindow.ShowInfo($"未找到可导入的文件。跳过 {discovery.SkippedEntries} 个路径。", "导入文件夹", this);
                            continue;
                        }
                        batch.Paths = discovery.Paths.ToList();
                    }
                    var options = batch.Options;
                    if (options == null && (batch.Paths.Count > 1 || discovery != null))
                    {
                        var batchWindow = new BatchImportWindow(batch.Paths, discovery) { Owner = this };
                        if (batchWindow.ShowDialog() != true) continue;
                        options = batchWindow.Options;
                    }
                    options ??= new BatchImportOptions([], true);
                    var feedback = App.ServiceProvider.GetRequiredService<SimilarityFeedbackService>();
                    var dismissed = await feedback.ReadAsync(root, _importCts.Token);
                    var progress = new Progress<ImportQueueProgress>(p =>
                    {
                        if (!ReferenceEquals(_importCts, currentRun) || currentRun.IsCancellationRequested) return;
                        _viewModel.ImportStatus = $"{p.Index}/{p.Total} · {p.FileName} · {p.Stage}";
                        _viewModel.ImportProgress = p.Percent;
                    });
                    var queue = App.ServiceProvider.GetRequiredService<ImportQueueService>();
                    var result = await queue.RunWithDecisionsAsync(batch.Paths, batch.Register, async (context, token) =>
                    {
                        using var scope = App.ServiceProvider.CreateScope();
                        var db = scope.ServiceProvider.GetRequiredService<TagEverything.Core.Data.LibraryDbContext>();
                        var duplicate = await Task.Run(() => _duplicateDetectionService.FindDuplicateAsync(db, context.FileHash, context.PHash, token,
                            DuplicateDetectionService.ReadHashes(context.MetadataJson, context.PHash), context.IsVideo,
                            App.Settings.Current.SimilarityThreshold, dismissed, context.MetadataJson), token);
                        if (duplicate.File != null)
                        {
                            var comparison = new DuplicateComparisonWindow(duplicate.File, context, duplicate.IsExact) { Owner = this };
                            comparison.ShowDialog();
                            if (!comparison.ProceedWithImport) return ImportOutcome.Skipped;
                            if (comparison.MarkAsDifferent)
                            {
                                await feedback.DismissAsync(root, duplicate.File.Hash, context.FileHash, token);
                                dismissed.Add(SimilarityFeedbackService.PairKey(duplicate.File.Hash, context.FileHash));
                            }
                        }
                        token.ThrowIfCancellationRequested();
                        if (options.ReviewEach)
                        {
                            var details = new FileDetailsWindow(context, root, token) { Owner = this };
                            foreach (var tag in options.Tags) details.Tags.Add(tag);
                            details.ShowDialog();
                            if (!details.Confirmed && details.ImportError != null) throw details.ImportError;
                            if (!details.Confirmed) return ImportOutcome.Skipped;
                        }
                        else
                        {
                            var copyProgress = new Progress<OperationProgress>(p =>
                            {
                                if (!ReferenceEquals(_importCts, currentRun) || currentRun.IsCancellationRequested) return;
                                _viewModel.ImportStatus = $"{System.IO.Path.GetFileName(context.FilePath)} · {p.Stage}";
                                _viewModel.ImportProgress = p.Percent;
                            });
                            await App.ServiceProvider.GetRequiredService<LibraryOperationsService>()
                                .ImportAsync(root, context, options.Tags, copyProgress, token);
                        }
                        return ImportOutcome.Imported;
                    }, progress, _importCts.Token);
                    var attempted = result.Items.Where(i => i.Outcome != ImportOutcome.Canceled).Select(i => i.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    // Keep failed items that were canceled or never reached during a retry.
                    _failedImports.RemoveAll(f => f.RegisterInPlace == batch.Register && attempted.Contains(f.Path) &&
                        (f.Tags ?? []).Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(options.Tags.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase) &&
                        f.ReviewEach == options.ReviewEach);
                    _failedImports.AddRange(result.Failures.Select(f => f with { Tags = options.Tags, ReviewEach = options.ReviewEach }));
                    completed += result.Completed;
                    skipped += result.Skipped;
                    failed += result.Failures.Count;
                    _viewModel.FailedImportsCount = _failedImports.Count;
                    _viewModel.ImportFailures = string.Join("\n", _failedImports.Select(f => $"{System.IO.Path.GetFileName(f.Path)}：{f.Error}"));
                    if (result.IsCanceled)
                    {
                        var canceled = result.CanceledCount + _pendingImports.Sum(b => b.Paths.Count);
                        _pendingImports.Clear();
                        _viewModel.ImportStatus = $"已取消剩余导入任务 · 成功 {completed} · 跳过 {skipped} · 失败 {failed} · 取消 {canceled} · 待重试 {_failedImports.Count}";
                        return;
                    }
                }
                _viewModel.ImportStatus = $"导入队列已完成 · 成功 {completed} · 跳过 {skipped} · 失败 {failed}" +
                    (_failedImports.Count == 0 ? "" : $" · 待重试 {_failedImports.Count}，可点击重试");
            }
            catch (OperationCanceledException) { _pendingImports.Clear(); _viewModel.ImportStatus = "已取消剩余导入任务"; }
            catch (Exception ex)
            {
                _pendingImports.Clear();
                _viewModel.ImportStatus = "导入队列未完成：" + ex.Message;
                if (!_closed) PromptWindow.ShowError(ex.Message, "导入队列失败", this);
            }
            finally
            {
                _importCts.Dispose();
                _importCts = null;
                _viewModel.IsImporting = false;
                if (!_closed)
                {
                    App.ServiceProvider.GetRequiredService<LibraryMonitorService>().RequestRefresh();
                    await _viewModel.LoadFilesAsync();
                }
            }
        }

        private void CancelImport_Click(object sender, RoutedEventArgs e) => _importCts?.Cancel();
        private async void ImportUntracked_Click(object sender, RoutedEventArgs e)
        {
            var monitor = App.ServiceProvider.GetRequiredService<LibraryMonitorService>();
            await RunImportsAsync(monitor.UntrackedFiles.ToList(), true);
        }
        private async void RetryImports_Click(object sender, RoutedEventArgs e)
        {
            if (_viewModel.IsImporting) return;
            var failed = _failedImports.ToList();
            foreach (var group in failed.GroupBy(f => (f.RegisterInPlace, f.ReviewEach, Tags: string.Join("\u001f", f.Tags ?? []))))
                _pendingImports.Enqueue((group.Select(f => f.Path).ToList(), group.Key.RegisterInPlace,
                    new BatchImportOptions(group.First().Tags ?? [], group.Key.ReviewEach), false));
            await ProcessImportsAsync();
        }
        private void DeleteSelectedFiles_Click(object sender, RoutedEventArgs e)
        {
            var selectedItems = _viewModel.Files.Where(f => f.IsSelected).ToList();
            if (selectedItems.Any())
            {
                _viewModel.DeleteMultipleFilesCommand.Execute(selectedItems);
            }
        }

        private void EditSelectedTags_Click(object sender, RoutedEventArgs e)
        {
            var selectedItems = _viewModel.Files.Where(f => f.IsSelected).ToList();
            if (selectedItems.Any() && _viewModel.EditMultipleTagsCommand.CanExecute(selectedItems))
            {
                _viewModel.EditMultipleTagsCommand.Execute(selectedItems);
            }
        }

        private void DeleteSelectedFilesDataGrid_Click(object sender, RoutedEventArgs e)
        {
            var selectedItems = FilesDataGrid.SelectedItems.Cast<FileRecord>().ToList();
            if (selectedItems.Any())
            {
                _viewModel.DeleteMultipleFilesCommand.Execute(selectedItems);
            }
        }

        private void EditSelectedTagsDataGrid_Click(object sender, RoutedEventArgs e)
        {
            var selectedItems = FilesDataGrid.SelectedItems.Cast<FileRecord>().ToList();
            if (selectedItems.Any() && _viewModel.EditMultipleTagsCommand.CanExecute(selectedItems))
            {
                _viewModel.EditMultipleTagsCommand.Execute(selectedItems);
            }
        }
        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            var text = SearchBox.Text;
            
            // Match #tagname followed by space or comma
            // Also match if it's at the end of the string when Enter is pressed (handled in KeyDown)
            var regex = new Regex(@"#([^, ]+)[, ]");
            var matches = regex.Matches(text);

            if (matches.Count > 0)
            {
                bool changed = false;
                foreach (Match match in matches)
                {
                    var tag = match.Groups[1].Value;
                    if (!string.IsNullOrWhiteSpace(tag))
                    {
                        if (!_viewModel.SearchTags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                        {
                            _viewModel.SearchTags.Add(tag);
                        }
                        
                        // Remove the full matched string (including the trailing space/comma)
                        text = text.Replace(match.Value, "");
                        changed = true;
                    }
                }

                if (changed)
                {
                    // Clean up trailing/leading separators left behind by replace
                    text = text.Trim(new[] { ' ', ',' });
                    
                    SearchBox.Text = text;
                    SearchBox.CaretIndex = text.Length;
                    _viewModel.SearchQuery = text;
                    
                    _viewModel.UpdateFilteredAvailableTags();
                    
                }
            }
        }

        private void SearchBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                var text = SearchBox.Text;
                
                // If user hits enter and there's a pending tag at the end without a trailing space
                var regex = new Regex(@"#([^, ]+)$");
                var match = regex.Match(text);

                if (match.Success)
                {
                    var tag = match.Groups[1].Value;
                    if (!string.IsNullOrWhiteSpace(tag))
                    {
                        if (!_viewModel.SearchTags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                        {
                            _viewModel.SearchTags.Add(tag);
                        }
                        
                        text = text.Replace(match.Value, "");
                        SearchBox.Text = text;
                        SearchBox.CaretIndex = text.Length;
                        _viewModel.SearchQuery = text;
                        _viewModel.UpdateFilteredAvailableTags();
                    }
                }

                // Trigger search on enter
                _ = _viewModel.LoadFilesAsync();
                TagSuggestionsPopup.IsOpen = false;
            }
        }

        private void SearchBox_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_viewModel.FilteredAvailableTags.Any() && !TagSuggestionsPopup.IsOpen)
            {
                TagSuggestionsPopup.IsOpen = true;
            }
        }

        private void TagSuggestion_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.CommandParameter is string tagName)
            {
                if (!_viewModel.SearchTags.Contains(tagName, StringComparer.OrdinalIgnoreCase))
                {
                    _viewModel.SearchTags.Add(tagName);
                    _viewModel.UpdateFilteredAvailableTags();
                    _ = _viewModel.LoadFilesAsync();
                }
                
                // Keep focus in search box to continue typing
                SearchBox.Focus();
                
                // Close popup if no more tags are available
                if (!_viewModel.FilteredAvailableTags.Any())
                {
                    TagSuggestionsPopup.IsOpen = false;
                }
            }
        }
        private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (TagSuggestionsPopup.IsOpen)
            {
                // If they click outside the popup and outside the search box, close the popup
                var clickedElement = e.OriginalSource as DependencyObject;
                
                bool clickedInsidePopup = false;
                bool clickedInsideSearchBox = false;

                var parent = clickedElement;
                while (parent != null)
                {
                    if (parent == TagSuggestionsPopup.Child)
                    {
                        clickedInsidePopup = true;
                        break;
                    }
                    if (parent == SearchBox)
                    {
                        clickedInsideSearchBox = true;
                        break;
                    }
                    parent = VisualTreeHelper.GetParent(parent);
                }

                if (!clickedInsidePopup && !clickedInsideSearchBox)
                {
                    TagSuggestionsPopup.IsOpen = false;
                }
            }
        }
    }
}
