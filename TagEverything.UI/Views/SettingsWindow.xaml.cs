using System;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using TagEverything.Core.Services;
using TagEverything.UI.Helpers;

namespace TagEverything.UI.Views
{
    public partial class SettingsWindow : Window, INotifyPropertyChanged
    {
        private bool _switching;
        private CancellationTokenSource? _maintenanceStop;
        private bool _canCancel;
        public AppUpdateService Updates { get; }
        public bool PathChanged { get; private set; } = false;
        public bool LibraryUpdated { get; private set; }
        private string _videoPreviewImageCountText = "1";
        public string VideoPreviewImageCountText
        {
            get => _videoPreviewImageCountText;
            set
            {
                _videoPreviewImageCountText = value;
                if (TryPreviewCount(out var count)) App.Settings.Current.VideoPreviewImageCount = count;
                OnPropertyChanged(); OnPropertyChanged(nameof(IsVideoPreviewCountValid)); OnPropertyChanged(nameof(VideoPreviewCountError));
            }
        }
        private bool TryPreviewCount(out int count) => int.TryParse(_videoPreviewImageCountText.Trim(), NumberStyles.None,
            CultureInfo.InvariantCulture, out count) && count > 0;
        public bool IsVideoPreviewCountValid => TryPreviewCount(out _);
        public string VideoPreviewCountError => IsVideoPreviewCountValid ? "" : "请输入大于 0 的整数。";
        public int SimilarityThreshold
        {
            get => App.Settings.Current.SimilarityThreshold;
            set { App.Settings.Current.SimilarityThreshold = Math.Clamp(value, 0, 64); OnPropertyChanged(); }
        }

        public string LibraryPath
        {
            get => App.Settings.Current.LibraryPath;
            set
            {
                App.Settings.Current.LibraryPath = value;
                OnPropertyChanged();
            }
        }

        public SettingsWindow() : this(App.ServiceProvider.GetRequiredService<AppUpdateService>()) { }

        public SettingsWindow(AppUpdateService updates)
        {
            Updates = updates;
            _videoPreviewImageCountText = App.Settings.Current.VideoPreviewImageCount.ToString(CultureInfo.InvariantCulture);
            InitializeComponent();
            DataContext = this;
        }

        private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
        {
            if (_switching || !Updates.CanCheck) return;
            try
            {
                var release = await Updates.CheckAsync();
                if (!IsVisible) return;
                if (release == null) PromptWindow.ShowInfo(Updates.Status, "检查更新", this);
                else if (PromptWindow.Confirm($"存在新版本 {release.DisplayVersion}，是否下载？\n下载完成后将自动运行安装程序。", "检查更新", "确定", this))
                    await DownloadUpdateAsync();
            }
            catch (Exception ex) { if (IsVisible) PromptWindow.ShowError(AppUpdateService.Describe(ex), "检查更新失败", this); }
        }

        private async void DownloadUpdate_Click(object sender, RoutedEventArgs e) => await DownloadUpdateAsync();
        private void CancelUpdate_Click(object sender, RoutedEventArgs e) => Updates.CancelDownload();

        private async Task DownloadUpdateAsync()
        {
            if (_switching || !Updates.CanDownload || !IsVideoPreviewCountValid) return;
            try
            {
                App.Settings.Save();
                await Updates.DownloadAsync();
            }
            catch (Exception ex) { if (IsVisible) PromptWindow.ShowError(AppUpdateService.Describe(ex), "更新失败", this); }
        }

        private async void ChangePath_Click(object sender, RoutedEventArgs e)
        {
            if (_switching || Updates.IsDownloading || !IsVideoPreviewCountValid) return;
            var dialog = new Ookii.Dialogs.Wpf.VistaFolderBrowserDialog
            {
                Description = "选择新的库文件夹",
                UseDescriptionForTitle = true,
                SelectedPath = App.Settings.Current.LibraryPath
            };

            if (dialog.ShowDialog() == true && dialog.SelectedPath != App.Settings.Current.LibraryPath)
                await SwitchLibraryAsync(dialog.SelectedPath);
        }

        private async Task SwitchLibraryAsync(string destination)
        {
            if (_switching || Updates.IsDownloading || !IsVideoPreviewCountValid) return;
            _switching = true;
            SettingsBody.IsEnabled = false;
            try
            {
                var previousPath = App.Settings.Current.LibraryPath;
                var fileService = App.ServiceProvider.GetRequiredService<FileManagementService>();
                var monitorService = App.ServiceProvider.GetRequiredService<LibraryMonitorService>();
                var recovery = await App.ServiceProvider.GetRequiredService<LibrarySwitchService>()
                    .SwitchAsync(previousPath, destination, path =>
                    {
                        LibraryPath = path;
                        App.Settings.Save();
                        fileService.UpdateLibraryRoot(path);
                        monitorService.UpdatePath(path);
                        App.ServiceProvider.GetRequiredService<LibraryMaintenanceService>().Start(path);
                    });
                PathChanged = true;
                if (recovery.Count > 0) PromptWindow.ShowInfo(string.Join("\n", recovery), "库恢复报告", this);
            }
            catch (Exception ex)
            {
                PromptWindow.ShowError($"无法切换库目录：{ex.Message}", "切换失败", this);
            }
            finally
            {
                _switching = false;
                SettingsBody.IsEnabled = true;
            }
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        private async void DeepCheck_Click(object sender, RoutedEventArgs e) => await RunLibraryCheckAsync(false);
        private async void RepairPreviews_Click(object sender, RoutedEventArgs e) => await RunLibraryCheckAsync(true);

        private Task RunLibraryCheckAsync(bool repairPreviews) => RunOperationAsync(async (token, progress) =>
        {
            var monitor = App.ServiceProvider.GetRequiredService<LibraryMonitorService>();
            var filesToCheck = 0;
            var scanProgress = new InlineProgress<LibraryScanProgress>(p =>
            {
                filesToCheck = Math.Max(filesToCheck, p.Total);
                progress.Report(new(p.Total == 0 ? p.Stage : $"{p.Stage} {p.Completed}/{p.Total}", p.Percent, Detail: p.FileName));
            });
            try
            {
                if (repairPreviews) await monitor.RetryFailedPreviewsAsync(scanProgress, token);
                else await monitor.ReconcileAsync(true, scanProgress, token);
                return repairPreviews ? filesToCheck == 0 ? "没有需要修复的预览" : "预览修复完成。" : "全量生成完成。";
            }
            finally
            {
                // A canceled scan may already have updated some files.
                LibraryUpdated = true;
                App.ServiceProvider.GetRequiredService<TagEverything.UI.Helpers.ThumbnailStoreService>().ClearCache();
                App.ServiceProvider.GetRequiredService<TagEverything.UI.Helpers.ShellPreviewService>().ClearCache();
            }
        }, repairPreviews ? "修复预览失败" : "全量生成失败");

        private async void Backup_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.SaveFileDialog { Title = "保存库备份", Filter = "TagEverything 备份|*.tagbackup", FileName = $"TagEverything-{DateTime.Now:yyyyMMdd-HHmmss}.tagbackup" };
            if (dialog.ShowDialog(this) == true)
                await RunBackupOperationAsync(async (token, progress) => { await new LibraryBackupService().CreateAsync(LibraryPath, dialog.FileName, token, progress); return "备份已保存：" + dialog.FileName; });
        }

        private async void ExportTags_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.SaveFileDialog { Title = "导出文件与标签清单", Filter = "JSON 标签清单|*.json", FileName = $"TagEverything-tags-{DateTime.Now:yyyyMMdd-HHmmss}.json" };
            if (dialog.ShowDialog(this) == true)
                await RunBackupOperationAsync(async (token, _) => { await new LibraryBackupService().ExportTagsAsync(LibraryPath, dialog.FileName, token); return "标签清单已保存：" + dialog.FileName; });
        }

        private async void RestoreBackup_Click(object sender, RoutedEventArgs e)
        {
            if (_switching || Updates.IsDownloading) return;
            var dialog = new Microsoft.Win32.OpenFileDialog { Title = "选择库备份", Filter = "TagEverything 备份|*.tagbackup" };
            if (dialog.ShowDialog(this) != true) return;
            await RestoreBackupAsync(dialog.FileName);
        }

        private async Task RestoreBackupAsync(string archivePath)
        {
            if (_switching || Updates.IsDownloading) return;
            BackupRestorePreview preview;
            using var previewStop = new CancellationTokenSource();
            var previewProgress = BeginMaintenance(previewStop);
            try { preview = await new LibraryBackupService().PreviewRestoreAsync(LibraryPath, archivePath, previewStop.Token, previewProgress); }
            catch (OperationCanceledException) when (previewStop.IsCancellationRequested) { MaintenanceStatus.Text = "已取消核验，库内容保持原样。"; return; }
            catch (Exception ex)
            {
                MaintenanceStatus.Text = "无法读取备份：" + ex.Message;
                PromptWindow.ShowError(ex.Message, "备份预览失败", this);
                return;
            }
            finally { EndMaintenance(); }
            var message = $"备份时间：{preview.Manifest.CreatedAtUtc.ToLocalTime():g}\n来源库：{preview.Manifest.LibraryPath}\n\n" +
                $"共 {preview.TotalFiles} 条记录\n内容匹配 {preview.MatchingFiles} 条，内容不同 {preview.DifferentFiles} 条\n文件缺失 {preview.MissingFiles} 条，无法核验 {preview.UnavailableFiles} 条\n\n" +
                "只有内容匹配的文件会建立关联，其余保留为缺失记录。确认时会再次核验。当前文件记录和标签将替换为备份内容，实际文件和回收站保持原样；操作前会自动备份当前数据库。";
            if (!PromptWindow.ConfirmDelete(message, "恢复库备份", "恢复备份"))
            { MaintenanceStatus.Text = "已取消恢复备份。"; return; }
            await RunBackupOperationAsync(async (token, progress) =>
            {
                var previous = await new LibraryBackupService().RestoreAsync(LibraryPath, archivePath, token, progress);
                App.ServiceProvider.GetRequiredService<TagEverything.UI.Helpers.ThumbnailStoreService>().ClearCache();
                App.ServiceProvider.GetRequiredService<TagEverything.UI.Helpers.ShellPreviewService>().ClearCache();
                App.ServiceProvider.GetRequiredService<LibraryMonitorService>().RequestRefresh();
                PathChanged = true;
                return "已恢复备份。恢复前的自动备份：" + previous;
            });
        }

        private Task RunMaintenanceAsync(Func<Task<string>> action) => RunBackupOperationAsync((_, _) => action());

        private IProgress<BackupProgress> BeginMaintenance(CancellationTokenSource stop)
        {
            _switching = true; SettingsBody.IsEnabled = false; _maintenanceStop = stop; _canCancel = true;
            MaintenanceStatus.Text = "正在准备…";
            MaintenanceProgress.Visibility = CancelMaintenanceButton.Visibility = Visibility.Visible;
            MaintenanceProgress.IsIndeterminate = true; CancelMaintenanceButton.IsEnabled = true;
            return new Progress<BackupProgress>(p =>
            {
                if (!ReferenceEquals(_maintenanceStop, stop)) return;
                _canCancel = p.CanCancel;
                CancelMaintenanceButton.IsEnabled = p.CanCancel && !stop.IsCancellationRequested;
                MaintenanceProgress.IsIndeterminate = false; MaintenanceProgress.Value = p.Percent;
                MaintenanceStatus.Text = p.Stage + (p.Detail == null ? "" : "\n" + p.Detail);
            });
        }

        private void EndMaintenance()
        {
            _maintenanceStop = null; _canCancel = false; _switching = false; SettingsBody.IsEnabled = true;
            MaintenanceProgress.Visibility = CancelMaintenanceButton.Visibility = Visibility.Collapsed;
        }

        private void CancelMaintenance_Click(object sender, RoutedEventArgs e)
        {
            if (!_canCancel || _maintenanceStop == null) return;
            _maintenanceStop.Cancel(); CancelMaintenanceButton.IsEnabled = false;
            MaintenanceStatus.Text = "正在取消，请稍候…";
        }

        private Task RunBackupOperationAsync(Func<CancellationToken, IProgress<BackupProgress>, Task<string>> action)
            => RunOperationAsync(action, "备份与迁移");

        private async Task RunOperationAsync(Func<CancellationToken, IProgress<BackupProgress>, Task<string>> action, string errorTitle)
        {
            if (_switching || Updates.IsDownloading || !IsVideoPreviewCountValid) return;
            using var stop = new CancellationTokenSource();
            var progress = BeginMaintenance(stop);
            try { MaintenanceStatus.Text = await action(stop.Token, progress); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { MaintenanceStatus.Text = "操作已取消。"; }
            catch (Exception ex) { MaintenanceStatus.Text = "操作失败：" + ex.Message; PromptWindow.ShowError(ex.Message, errorTitle, this); }
            finally { EndMaintenance(); }
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (_switching)
            {
                e.Cancel = true;
                if (_canCancel) CancelMaintenance_Click(this, new RoutedEventArgs());
            }
            else
            {
                if (!IsVideoPreviewCountValid)
                {
                    e.Cancel = true;
                    VideoPreviewCountInput.Focus();
                    base.OnClosing(e);
                    return;
                }
                try { App.Settings.Save(); }
                catch (Exception ex) { e.Cancel = true; PromptWindow.ShowError(ex.Message, "保存设置失败", this); }
            }
            base.OnClosing(e);
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? name = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
}
