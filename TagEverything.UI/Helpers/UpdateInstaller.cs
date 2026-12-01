using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using TagEverything.Core.Services;

namespace TagEverything.UI.Helpers;

/// <summary>An elevated copy is used only when the installation folder is protected.</summary>
public static class UpdateInstaller
{
    private sealed record WorkerMessage(string Kind, long Received = 0, long Total = 0, string? Error = null, int ProcessId = 0);

    public static async Task<Process?> DownloadAndRunAsync(UpdateRelease release, IProgress<UpdateDownloadProgress> progress, CancellationToken token)
    {
        try
        {
            var directory = Path.Combine(AppContext.BaseDirectory, "Updates");
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".probe");
            using var file = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (UnauthorizedAccessException)
        {
            return await RunElevatedAsync(release, progress, token);
        }
        using var releases = new ReleaseUpdateService(typeof(App).Assembly.GetName().Version!);
        var path = await releases.DownloadAsync(release, AppContext.BaseDirectory, progress, token);
        token.ThrowIfCancellationRequested();
        return StartInstaller(path);
    }

    private static Process StartInstaller(string path)
    {
        var start = new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = AppContext.BaseDirectory };
        // Keep an existing portable/custom installation in the same folder. Inno Setup handles
        // closing/restarting the application; canceling its wizard leaves the application open.
        start.ArgumentList.Add("/DIR=" + Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        start.ArgumentList.Add("/CLOSEAPPLICATIONS");
        start.ArgumentList.Add("/RESTARTAPPLICATIONS");
        return Process.Start(start) ?? throw new IOException("无法启动更新安装程序。" );
    }

    private static async Task<Process?> RunElevatedAsync(UpdateRelease release, IProgress<UpdateDownloadProgress> progress, CancellationToken token)
    {
        var id = "TagEverything-Update-" + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(id, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas", WorkingDirectory = AppContext.BaseDirectory };
        start.ArgumentList.Add("--update-worker");
        start.ArgumentList.Add(id);
        start.ArgumentList.Add(release.Tag);
        var worker = Process.Start(start) ?? throw new IOException("无法启动更新下载程序。" );
        using var connect = CancellationTokenSource.CreateLinkedTokenSource(token);
        connect.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await pipe.WaitForConnectionAsync(connect.Token);
            using var reader = new StreamReader(pipe);
            // Disconnecting the pipe tells the elevated downloader to cancel and remove its partial file.
            using var cancellation = token.Register(() => pipe.Dispose());
            while (await reader.ReadLineAsync(token) is { } line)
            {
                var message = JsonSerializer.Deserialize<WorkerMessage>(line) ?? throw new IOException("更新下载程序返回了无效信息。" );
                if (message.Kind == "progress") progress.Report(new(message.Received, message.Total));
                else if (message.Kind == "started")
                {
                    try
                    {
                        var installer = Process.GetProcessById(message.ProcessId);
                        worker.Dispose();
                        return installer;
                    }
                    catch (ArgumentException) { return worker; } // Setup already exited.
                }
                else if (message.Kind == "error") throw new IOException(message.Error);
            }
            throw new IOException("更新下载程序已退出，请重试。" );
        }
        catch (Exception) when (token.IsCancellationRequested) { worker.Dispose(); throw new OperationCanceledException(token); }
        catch { worker.Dispose(); throw; }
    }

    public static int RunWorker(string[] args)
    {
        if (args.Length != 3 || args[0] != "--update-worker" || !args[1].StartsWith("TagEverything-Update-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(args[1]["TagEverything-Update-".Length..], "N", out _) || !ReleaseUpdateService.TryParseVersion(args[2], out _)) return 2;
        try { return WorkerAsync(args[1], args[2]).GetAwaiter().GetResult(); }
        catch (Exception ex) { Trace.TraceWarning("更新下载进程失败：" + ex.Message); return 1; }
    }

    private static async Task<int> WorkerAsync(string pipeName, string expectedTag)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var stop = new CancellationTokenSource();
        await pipe.ConnectAsync(30000, stop.Token).ConfigureAwait(false);
        using var reader = new StreamReader(pipe);
        using var writer = new StreamWriter(pipe) { AutoFlush = true };
        void Send(WorkerMessage message) { lock (writer) writer.WriteLine(JsonSerializer.Serialize(message)); }
        async Task WatchParentAsync()
        {
            try { await reader.ReadLineAsync(stop.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
            finally { stop.Cancel(); }
        }
        var parent = WatchParentAsync();
        try
        {
            using var releases = new ReleaseUpdateService(typeof(App).Assembly.GetName().Version!);
            // Re-fetch metadata from the fixed repository rather than accepting privileged paths/URLs.
            var release = await releases.CheckAsync(stop.Token).ConfigureAwait(false);
            if (release == null || release.Tag != expectedTag) throw new IOException("最新发布版本已变化，请重新检查更新。" );
            var progress = new WorkerProgress(p => Send(new("progress", p.Received, p.Total)));
            var path = await releases.DownloadAsync(release, AppContext.BaseDirectory, progress, stop.Token).ConfigureAwait(false);
            stop.Token.ThrowIfCancellationRequested();
            using var installer = StartInstaller(path);
            Send(new("started", ProcessId: installer.Id));
            // Exit this copy before setup replaces TagEverything.exe. The parent watches setup.
            return 0;
        }
        catch (Exception ex)
        {
            if (!stop.IsCancellationRequested) Send(new("error", Error: AppUpdateService.Describe(ex)));
            return 1;
        }
        finally { stop.Cancel(); await parent.ConfigureAwait(false); }
    }

    private sealed class WorkerProgress(Action<UpdateDownloadProgress> report) : IProgress<UpdateDownloadProgress>
    {
        public void Report(UpdateDownloadProgress value) => report(value);
    }
}
