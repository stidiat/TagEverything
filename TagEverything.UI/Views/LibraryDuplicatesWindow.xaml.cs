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
        ScanButton.IsEnabled = KindFilter.IsEnabled = GroupList.IsEnabled = FileList.IsEnabled = !busy;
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
            foreach (var item in previous) item.Record.IsSelected = false;
        var group = GroupList.SelectedItem as LibraryDuplicateGroup;
        FileList.ItemsSource = group?.Files.Select(f => new DuplicateFileView(f)).ToList();
        GroupHint.Text = group == null ? "选择左侧分组查看文件。" : group.IsExact
            ? "本组文件的 SHA-256 相同。请核对名称、路径等信息后，勾选需要移入回收站的副本。"
            : "本组由画面相似关系关联，成员之间不保证两两相似。请逐项核对；勾选两个不同内容的文件可标记该对为误报。";
        UpdateSelection();
    }
    private List<FileRecord> Selected() => FileList.Items.Cast<DuplicateFileView>().Select(v => v.Record).Where(f => f.IsSelected).ToList();
    private void Selection_Changed(object sender, RoutedEventArgs e) => UpdateSelection();
    private void UpdateSelection()
    {
        if (DeleteButton == null || FileList == null) return;
        var selected = Selected();
        DeleteButton.IsEnabled = _work == null && selected.Count > 0 && selected.Count < FileList.Items.Count;
        DismissButton.IsEnabled = _work == null && GroupList.SelectedItem is LibraryDuplicateGroup { IsExact: false } &&
            selected.Count == 2 && !string.IsNullOrWhiteSpace(selected[0].Hash) && !string.IsNullOrWhiteSpace(selected[1].Hash) && selected[0].Hash != selected[1].Hash;
        SelectionText.Text = selected.Count == 0 ? "未选中文件。每组至少保留一个文件。" : $"已选 {selected.Count} 个文件，共 {new Converters.FileSizeConverter().Convert(selected.Sum(f => f.Size), typeof(string), null!, System.Globalization.CultureInfo.CurrentCulture)}。每组至少保留一个文件。";
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_work != null) return;
        var selected = Selected();
        if (selected.Count == 0 || selected.Count >= FileList.Items.Count) return;
        if (!PromptWindow.ConfirmDelete($"以下 {selected.Count} 个文件将移入回收站，文件和标签保留 30 天：\n" +
            string.Join("\n", selected.Take(10).Select(f => f.RelativePath)) + (selected.Count > 10 ? "\n…" : ""), "确认整理文件", "移入回收站")) return;
        await RunActionAsync(async token =>
        {
            await _operations.DeleteAsync(_root, selected, token);
            Changed = true;
        }, $"已将 {selected.Count} 个文件移入回收站。");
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
