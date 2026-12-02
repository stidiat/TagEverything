using System.Net;
using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using TagEverything.Core.Services;
using TagEverything.UI.Helpers;
using TagEverything.UI.Views;

internal static partial class Program
{
    private static void CheckApplicationUpdates(Window main)
    {
        var response = new TaskCompletionSource<HttpResponseMessage>();
        var requests = 0;
        using var http = new HttpClient(new UpdateHttpHandler((_, token) => requests++ == 0 ? response.Task.WaitAsync(token) : Task.FromResult(UpdateResponse())));
        var attempts = 0;
        var cancelDownload = true;
        var finishDownload = new TaskCompletionSource();
        using var updates = new AppUpdateService(new ReleaseUpdateService(new(1, 2, 5, 0), http), async (_, progress, token) =>
        {
            attempts++;
            progress.Report(new(50, 100));
            if (cancelDownload) await Task.Delay(Timeout.Infinite, token);
            else await finishDownload.Task.WaitAsync(token);
            return null;
        });
        var silent = updates.CheckSilentlyAsync();
        var window = new SettingsWindow(updates) { Owner = main };
        window.Show();
        Require(!((Button)window.FindName("CheckUpdateButton")).IsEnabled, "Settings reflect the background version check in progress");
        response.SetResult(UpdateResponse());
        PumpUntil(() => silent.IsCompleted && ((Button)window.FindName("DownloadUpdateButton")).IsVisible);
        Require(((TextBlock)window.FindName("UpdateNotice")).Text == "存在新版本 1.3.0", "Silent check displays the new version below the update buttons");
        Capture(window, "settings-update");
        window.Close();
        window = new SettingsWindow(updates) { Owner = main };
        window.Show();
        Require(((TextBlock)window.FindName("UpdateNotice")).Text.Contains("1.3.0"), "Update result survives reopening settings");
        var check = (Button)window.FindName("CheckUpdateButton");
        WithUpdatePrompt(prompt =>
        {
            Require(((TextBlock)prompt.FindName("MessageText")).Text.Contains("存在新版本 1.3.0，是否下载"), "Manual check asks whether to download the detected version");
            ((Button)prompt.FindName("CancelButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }, () => check.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
        Require(attempts == 0 && updates.CanDownload, "Declining the prompt does not download and retains the update notice");
        var download = (Button)window.FindName("DownloadUpdateButton");
        download.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        download.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        PumpUntil(() => updates.DownloadPercent == 50);
        Require(attempts == 1 && updates.IsDownloading && !download.IsEnabled && !check.IsEnabled, "Download progress disables duplicate update actions");
        window.Close();
        window = new SettingsWindow(updates) { Owner = main };
        window.Show();
        Require(updates.IsDownloading && ((TextBlock)window.FindName("UpdateStatus")).Text.Contains("50%"), "Downloads continue while settings is closed");
        updates.CancelDownload();
        PumpUntil(() => !updates.IsDownloading);
        Require(!updates.InstallerStarted && updates.CanDownload, "Canceling download allows retry without launching setup");
        cancelDownload = false;
        WithUpdatePrompt(prompt => ((Button)prompt.FindName("ActionButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)),
            () => ((Button)window.FindName("CheckUpdateButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
        Require(updates.IsDownloading && attempts == 2, "Confirming manual check uses the same download workflow");
        finishDownload.SetResult();
        PumpUntil(() => !updates.IsDownloading);
        Require(updates.InstallerStarted && updates.Status.Contains("已启动安装程序"), "Successful download automatically starts installation");
        window.Close();

        using var offlineHttp = new HttpClient(new UpdateHttpHandler((_, _) => throw new HttpRequestException("离线测试")));
        using var offline = new AppUpdateService(new ReleaseUpdateService(new(1, 0, 0), offlineHttp));
        var count = Application.Current.Windows.Count;
        var failed = offline.CheckSilentlyAsync();
        PumpUntil(() => failed.IsCompleted);
        Require(failed.IsCompletedSuccessfully && Application.Current.Windows.Count == count, "Startup check failures remain silent");
        window = new SettingsWindow(offline) { Owner = main };
        window.Show();
        WithUpdatePrompt(prompt =>
        {
            Require(prompt.Title == "检查更新失败", "Manual network failure displays a useful error");
            ((Button)prompt.FindName("ActionButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }, () => ((Button)window.FindName("CheckUpdateButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
        window.Close();
        using var currentHttp = new HttpClient(new UpdateHttpHandler((_, _) => Task.FromResult(UpdateResponse())));
        using var current = new AppUpdateService(new ReleaseUpdateService(new(1, 3, 0), currentHttp));
        window = new SettingsWindow(current) { Owner = main };
        window.Show();
        WithUpdatePrompt(prompt =>
        {
            Require(((TextBlock)prompt.FindName("MessageText")).Text.Contains("当前已是最新版本"), "Manual check explains that the installed version is current");
            ((Button)prompt.FindName("ActionButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }, () => ((Button)window.FindName("CheckUpdateButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
        Require(!((Button)window.FindName("DownloadUpdateButton")).IsVisible, "Current version has no download button");
        window.Close();
        using var retryHttp = new HttpClient(new UpdateHttpHandler((_, _) => Task.FromResult(UpdateResponse())));
        using var retry = new AppUpdateService(new ReleaseUpdateService(new(1, 2, 5), retryHttp), (_, _, _) =>
        {
            var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("/d"); start.ArgumentList.Add("/c"); start.ArgumentList.Add("exit /b 2");
            return Task.FromResult<Process?>(Process.Start(start));
        });
        var retryCheck = retry.CheckAsync();
        PumpUntil(() => retryCheck.IsCompleted);
        var launch = retry.DownloadAsync();
        PumpUntil(() => launch.IsCompleted && !retry.InstallerStarted);
        Require(retry.CanDownload && retry.Status.Contains("安装程序已退出"), "Exiting the installer wizard allows downloading again");
        Console.WriteLine("PASS application updates: silent/manual checks, prompts, shared state, download progress, cancellation, retry and installer launch.");
    }

    private static HttpResponseMessage UpdateResponse() => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new
        {
            tag_name = "V1.3.0", draft = false, prerelease = false,
            assets = new[] { new { name = "TagEverything-V1.3.0-Win-x64.exe", size = 100,
                digest = "sha256:" + new string('a', 64),
                browser_download_url = "https://github.com/stidiat/TagEverything/releases/download/V1.3.0/TagEverything-V1.3.0-Win-x64.exe" } }
        }))
    };

    private static void WithUpdatePrompt(Action<Window> respond, Action action)
    {
        Exception? error = null;
        var handled = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        timer.Tick += (_, _) =>
        {
            var prompt = Application.Current.Windows.Cast<Window>().FirstOrDefault(w => w.GetType().Name == "PromptWindow");
            if (prompt == null) return;
            handled = true;
            timer.Stop();
            try { respond(prompt); }
            catch (Exception ex) { error = ex; prompt.Close(); }
        };
        timer.Start();
        try { action(); PumpUntil(() => handled); }
        finally { timer.Stop(); }
        if (error != null) throw error;
    }

    private sealed class UpdateHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }
}
