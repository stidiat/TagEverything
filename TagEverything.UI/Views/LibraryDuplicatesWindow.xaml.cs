using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using TagEverything.Core.Data;
using TagEverything.Core.Models;
using TagEverything.Core.Services;

namespace TagEverything.UI.Views;

public sealed record DuplicateFileView(FileRecord Record)
{
    public string MediaDetails
    {
        get
        {
            try
            {
                var data = JObject.Parse(Record.MetadataJson);
                return string.Join(" · ", new[] { data["Resolution"]?.ToString(),
                    data["Duration"] is { } duration ? $"时长 {duration} 秒" : null }.Where(s => !string.IsNullOrWhiteSpace(s)));
            }
            catch (Newtonsoft.Json.JsonException) { return string.Empty; }
        }
    }
}

public partial class LibraryDuplicatesWindow : Window
{
    private readonly string _root = App.Settings.Current.LibraryPath;
    private readonly LibraryOperationsService _operations = App.ServiceProvider.GetRequiredService<LibraryOperationsService>();
    private readonly SimilarityFeedbackService _feedback = App.ServiceProvider.GetRequiredService<SimilarityFeedbackService>();
    private CancellationTokenSource? _work;
    private LibraryDuplicateResult? _result;
    private bool _closeRequested;
    public bool Changed { get; private set; }

    public LibraryDuplicatesWindow() => InitializeComponent();
    private async void Window_Loaded(object sender, RoutedEventArgs e) => await ScanAsync();
    private async void Scan_Click(object sender, RoutedEventArgs e) { if (_work == null) await ScanAsync(); }

    private void SetBusy(bool busy, bool scanning = false)
    {
        ScanButton.IsEnabled = KindFilter.IsEnabled = GroupList.IsEnabled = FileList.IsEnabled = FileTable.IsEnabled = !busy;
        CancelButton.IsEnabled = busy && scanning;
        ScanProgress.Visibility = scanning ? Visibility.Visible : Visibility.Collapsed;
        UpdateSelection();
    }

    private async Task ScanAsync(string? message = null)
    {
        using var stop = new CancellationTokenSource();
        _work = stop;
        _result = null;
        GroupList.ItemsSource = null;
        ScanProgress.Value = 0; ScanProgress.IsIndeterminate = true;
        StatusText.Text = "正在读取全库文件记录…";
        SetBusy(true, true);
        var threshold = App.Settings.Current.SimilarityThreshold;
        var progress = new Progress<DuplicateScanProgress>(p =>
        {
            if (_work != stop || stop.IsCancellationRequested) return;
            ScanProgress.IsIndeterminate = false;
            ScanProgress.Value = p.Total == 0 ? 100 : p.Completed * 100d / p.Total;
            StatusText.Text = $"正在比较画面特征 {p.Completed}/{p.Total}…";
        });
        try
        {
            _result = await Task.Run(async () =>
            {
                await using var db = new LibraryDbContext(_root);
                return await new LibraryDuplicateService().ScanAsync(db, threshold,
                    await _feedback.ReadAsync(_root, stop.Token), progress, stop.Token);
            });
            ApplyFilter();
            var exact = _result.Groups.Count(g => g.IsExact);
            var similar = _result.Groups.Count - exact;
            StatusText.Text = (message == null ? "" : message + " ") +
                $"已检查 {_result.FileCount} 个可用文件：完全重复 {exact} 组，画面相似 {similar} 组（阈值 {threshold}）。" +
                $" {_result.VisualFileCount} 个文件有画面特征；缺失文件不参与。";
            if (_result.Groups.Count == 0) GroupHint.Text = "未发现重复或画面相似分组。可先刷新文件库；旧文件缺少画面特征时，可在设置中执行全量生成。";
        }
        catch (OperationCanceledException) { StatusText.Text = "已取消扫描。点击“重新扫描”可再次检查。"; }
        catch (Exception ex) { StatusText.Text = "扫描失败：" + ex.Message; }
        finally
        {
            _work = null;
            SetBusy(false);
            if (_closeRequested) Close();
        }
    }

    private void ApplyFilter()
    {
        if (_result == null) return;
        GroupList.ItemsSource = _result.Groups.Where(g => KindFilter.SelectedIndex == 0 || g.IsExact == (KindFilter.SelectedIndex == 1)).ToList();
        GroupList.SelectedIndex = GroupList.Items.Count > 0 ? 0 : -1;
        if (GroupList.Items.Count == 0) GroupHint.Text = "当前分类没有待整理的分组。";
    }
    private void Filter_Changed(object sender, SelectionChangedEventArgs e) { if (IsLoaded && _work == null) ApplyFilter(); }
    private void Group_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (FileList == null) return;
        if (FileList.ItemsSource is IEnumerable<DuplicateFileView> previous)
            foreach (var item in previous)
            {
                item.Record.PropertyChanged -= Record_PropertyChanged;
                item.Record.IsSelected = false;
            }
        var group = GroupList.SelectedItem as LibraryDuplicateGroup;
        var files = group?.Files.Select(f => new DuplicateFileView(f)).ToList() ?? [];
        foreach (var item in files) item.Record.PropertyChanged += Record_PropertyChanged;
        FileList.ItemsSource = files;
        GroupHint.Text = group == null ? "选择左侧分组查看文件。" : group.IsExact
            ? "本组文件的 SHA-256 相同。勾选副本后，可以仅回收，也可以合并标签后再回收。"
            : "本组由画面相似关系关联，成员之间不保证两两相似。请逐项核对；勾选两个不同内容的文件可标记该对为误报。";
        UpdateSelection();
    }
    private List<FileRecord> Selected() => FileList.Items.Cast<DuplicateFileView>().Select(v => v.Record).Where(f => f.IsSelected).ToList();
    private void Record_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FileRecord.IsSelected)) UpdateSelection();
    }
    private void UpdateSelection()
    {
        if (RecycleButton == null || FileList == null || KeeperFile == null) return;
        var selected = Selected();
        var exact = GroupList.SelectedItem is LibraryDuplicateGroup { IsExact: true };
        var canDelete = selected.Count > 0 && selected.Count < FileList.Items.Count;
        KeeperPanel.Visibility = exact && canDelete ? Visibility.Visible : Visibility.Collapsed;
        KeeperFile.IsEnabled = _work == null;
        var candidates = exact && canDelete
            ? FileList.Items.Cast<DuplicateFileView>().Select(v => v.Record).Where(f => !f.IsSelected).ToList()
            : [];
        if (KeeperFile.ItemsSource is not IEnumerable<FileRecord> previous || !previous.SequenceEqual(candidates))
        {
            var previousKeeper = KeeperFile.SelectedItem as FileRecord;
            KeeperFile.ItemsSource = candidates;
            KeeperFile.SelectedItem = candidates.FirstOrDefault(f => f.Id == previousKeeper?.Id) ?? candidates.FirstOrDefault();
        }
        MergeButton.Visibility = exact ? Visibility.Visible : Visibility.Collapsed;
        MergeButton.IsEnabled = exact && _work == null && canDelete;
        RecycleButton.IsEnabled = _work == null && canDelete;
        RecycleButton.Content = exact ? "仅回收副本" : "将选中文件移入回收站";
        DismissButton.IsEnabled = _work == null && GroupList.SelectedItem is LibraryDuplicateGroup { IsExact: false } &&
            selected.Count == 2 && !string.IsNullOrWhiteSpace(selected[0].Hash) && !string.IsNullOrWhiteSpace(selected[1].Hash) && selected[0].Hash != selected[1].Hash;
        SelectionText.Text = selected.Count == 0 ? "未选中文件。每组至少保留一个文件。" : $"已选 {selected.Count} 个文件，共 {new Converters.FileSizeConverter().Convert(selected.Sum(f => f.Size), typeof(string), null!, System.Globalization.CultureInfo.CurrentCulture)}。每组至少保留一个文件。";
    }

    private async void Recycle_Click(object sender, RoutedEventArgs e) => await RecycleSelectedAsync(mergeTags: false);
    private async void Merge_Click(object sender, RoutedEventArgs e) => await RecycleSelectedAsync(mergeTags: true);

    private async Task RecycleSelectedAsync(bool mergeTags)
    {
        if (_work != null) return;
        var selected = Selected();
        if (selected.Count == 0 || selected.Count >= FileList.Items.Count) return;
        var exact = GroupList.SelectedItem is LibraryDuplicateGroup { IsExact: true };
        var keeper = mergeTags ? KeeperFile.SelectedItem as FileRecord : null;
        if (mergeTags && (!exact || keeper == null)) return;
        var message = $"以下 {selected.Count} 个文件将移入回收站，文件和原有标签保留 30 天。\n" +
            string.Join("\n", selected.Take(10).Select(f => f.RelativePath)) + (selected.Count > 10 ? "\n…" : "");
        if (keeper != null)
        {
            var tags = selected.Append(keeper).SelectMany(f => f.Tags).Select(t => t.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
            message = $"保留文件：{keeper.RelativePath}\n合并后标签：{(tags.Count == 0 ? "无" : string.Join("、", tags))}\n\n" + message;
        }
        var action = mergeTags ? "合并并移入回收站" : exact ? "仅回收副本" : "移入回收站";
        if (!PromptWindow.ConfirmDelete(message, "确认整理文件", action, this)) return;
        await RunActionAsync(async token =>
        {
            if (keeper == null) await _operations.DeleteAsync(_root, selected, token);
            else await _operations.ConsolidateDuplicatesAsync(_root, keeper, selected, token);
            Changed = true;
        }, keeper == null ? $"已将 {selected.Count} 个文件移入回收站。" : $"已合并标签，将 {selected.Count} 个副本移入回收站。");
    }
    private async void Dismiss_Click(object sender, RoutedEventArgs e)
    {
        if (!DismissButton.IsEnabled) return;
        var selected = Selected();
        await RunActionAsync(token => _feedback.DismissAsync(_root, selected[0].Hash, selected[1].Hash, token),
            "已标记该对文件为误报；其他相似关系仍会保留。");
    }
    private async Task RunActionAsync(Func<CancellationToken, Task> action, string message)
    {
        using var stop = new CancellationTokenSource();
        _work = stop; SetBusy(true);
        StatusText.Text = "正在整理文件…";
        string? failure = null;
        try { await Task.Run(() => action(stop.Token)); }
        catch (OperationCanceledException) { failure = "已取消整理。"; }
        catch (Exception ex) { failure = "整理失败：" + ex.Message; }
        finally { _work = null; SetBusy(false); }
        if (_closeRequested) { Close(); return; }
        await ScanAsync(failure ?? message);
    }
    private void Preview_Click(object sender, RoutedEventArgs e)
    {
        if (_work == null && ((FrameworkElement)sender).DataContext is DuplicateFileView item)
            new QuickPreviewWindow(item.Record, _root) { Owner = this }.ShowDialog();
    }
    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (_work != null || ((FrameworkElement)sender).DataContext is not DuplicateFileView item) return;
        try { Process.Start(new ProcessStartInfo(new FileManagementService(_root).GetLibraryFilePath(item.Record.RelativePath)) { UseShellExecute = true }); }
        catch (Exception ex) { PromptWindow.ShowError(ex.Message, "打开文件失败", this); }
    }
    private void Cancel_Click(object sender, RoutedEventArgs e) { _work?.Cancel(); CancelButton.IsEnabled = false; }
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    protected override void OnClosing(CancelEventArgs e)
    {
        if (_work != null) { _closeRequested = true; _work.Cancel(); e.Cancel = true; }
        base.OnClosing(e);
    }
}
