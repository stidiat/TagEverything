using System.ComponentModel;
using System.Diagnostics;
using TagEverything.Core.Services;

namespace TagEverything.UI.Helpers;

/// <summary>Shared update state survives closing and reopening Settings.</summary>
public sealed class AppUpdateService : INotifyPropertyChanged, IDisposable
{
    private readonly ReleaseUpdateService _releases;
    private readonly Func<UpdateRelease, IProgress<UpdateDownloadProgress>, CancellationToken, Task<Process?>> _install;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _downloadStop;
    private Task<UpdateRelease?>? _check;
    public event PropertyChangedEventHandler? PropertyChanged;
    public UpdateRelease? AvailableRelease { get; private set; }
    public bool IsChecking { get; private set; }
    public bool IsDownloading { get; private set; }
    public bool InstallerStarted { get; private set; }
    public bool CanCheck => !IsChecking && !IsDownloading && !InstallerStarted;
    public bool CanDownload => AvailableRelease != null && CanCheck;
    public bool HasUpdate => AvailableRelease != null;
    public string CurrentVersion => _releases.CurrentVersion.ToString();
    public string UpdateNotice => AvailableRelease is { } release ? $"存在新版本 {release.DisplayVersion}" : "";
    public string Status { get; private set; } = "";
    public double DownloadPercent { get; private set; }

    public AppUpdateService() : this(new ReleaseUpdateService(typeof(App).Assembly.GetName().Version!)) { }

    public AppUpdateService(ReleaseUpdateService releases,
        Func<UpdateRelease, IProgress<UpdateDownloadProgress>, CancellationToken, Task<Process?>>? install = null)
    {
        _releases = releases;
        _install = install ?? UpdateInstaller.DownloadAndRunAsync;
    }

    public Task<UpdateRelease?> CheckAsync()
    {
        if (_check is { IsCompleted: false }) return _check;
        if (IsDownloading || InstallerStarted) return Task.FromResult(AvailableRelease);
        return _check = CheckCoreAsync();
    }

    private async Task<UpdateRelease?> CheckCoreAsync()
    {
        IsChecking = true;
        Status = "正在检查更新…";
        Notify();
        try
        {
            var release = await _releases.CheckAsync(_lifetime.Token);
            AvailableRelease = release;
            Status = release == null ? $"当前已是最新版本 {CurrentVersion}" : "";
            return release;
        }
        catch (Exception ex)
        {
            Status = "检查更新失败：" + Describe(ex);
            throw;
        }
        finally { IsChecking = false; Notify(); }
    }

    public async Task CheckSilentlyAsync()
    {
        try { await CheckAsync(); }
        catch (Exception ex) { Trace.TraceWarning("后台检查更新失败：" + ex.Message); }
    }

    public async Task DownloadAsync()
    {
        if (!CanDownload || AvailableRelease is not { } release) return;
        IsDownloading = true;
        DownloadPercent = 0;
        Status = "正在准备下载更新…";
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _downloadStop = stop;
        Notify();
        try
        {
            var progress = new Progress<UpdateDownloadProgress>(p =>
            {
                if (!ReferenceEquals(_downloadStop, stop) || stop.IsCancellationRequested) return;
                DownloadPercent = p.Percent;
                Status = $"正在下载更新 {p.Percent:F0}%（{p.Received / 1048576.0:F1} / {p.Total / 1048576.0:F1} MB）";
                Notify();
            });
            var installer = await _install(release, progress, stop.Token);
            InstallerStarted = true;
            Status = "下载完成，已启动安装程序。请按安装向导完成更新。";
            if (installer != null) _ = WatchInstallerAsync(installer);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { Status = "已取消下载。"; }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { Status = "已取消管理员授权或安装。可点击下载更新重试。"; }
        catch (Exception ex) { Status = "更新失败：" + Describe(ex); throw; }
        finally { _downloadStop = null; IsDownloading = false; Notify(); }
    }

    public void CancelDownload() => _downloadStop?.Cancel();

    private async Task WatchInstallerAsync(Process process)
    {
        using (process)
        {
            try
            {
                await process.WaitForExitAsync(_lifetime.Token);
                InstallerStarted = false;
                Status = "安装程序已退出，可重新检查或下载更新。";
                Notify();
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (Exception ex) { Trace.TraceWarning("无法获取更新安装程序状态：" + ex.Message); InstallerStarted = false; Notify(); }
        }
    }
    public static string Describe(Exception ex) => ex is OperationCanceledException ? "网络请求超时，请稍后重试。" : ex.Message;
    private void Notify() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    public void Dispose() { _lifetime.Cancel(); _lifetime.Dispose(); _releases.Dispose(); }
}
