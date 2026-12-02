namespace TagEverything.Core.Services;

/// <summary>Runs periodic cleanup with a short write lease per chunk.</summary>
public sealed class LibraryMaintenanceService(LibraryOperationsService operations, TimeSpan? interval = null) : IDisposable
{
    private readonly object _sync = new();
    private readonly TimeSpan _interval = interval == null ? TimeSpan.FromHours(1)
        : interval > TimeSpan.Zero ? interval.Value : throw new ArgumentOutOfRangeException(nameof(interval));
    private CancellationTokenSource? _active;
    private readonly List<Task> _workers = [];
    private bool _disposed;
    public Task Completion { get; private set; } = Task.CompletedTask;
    public event EventHandler<LibraryMonitorErrorEventArgs>? Error;
    public void Start(string root)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _active?.Cancel();
            var stop = _active = new();
            var firstSweep = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Completion = firstSweep.Task;
            _workers.RemoveAll(t => t.IsCompleted);
            _workers.Add(Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        try
                        {
                            while (await operations.PurgeDeletedBatchAsync(root, 2, stop.Token) > 0)
                                await Task.Delay(100, stop.Token);
                        }
                        catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
                        catch (Exception ex) { if (!stop.IsCancellationRequested) Error?.Invoke(this, new("回收站清理", ex)); }
                        finally { firstSweep.TrySetResult(); }
                        await Task.Delay(_interval, stop.Token);
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                finally
                {
                    firstSweep.TrySetResult();
                    lock (_sync) { if (ReferenceEquals(_active, stop)) _active = null; stop.Dispose(); }
                }
            }));
        }
    }
    public Task StopAsync() { lock (_sync) { _active?.Cancel(); return Task.WhenAll(_workers); } }
    public void Dispose() { lock (_sync) { _disposed = true; _active?.Cancel(); } }
}
