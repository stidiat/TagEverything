namespace TagEverything.Core.Services;

// A scan may yield to imports/deletes during expensive reads. Every return to writing
// rechecks recovery state; callers must also compare the database row with their snapshot.
internal sealed class LibraryScanLease(string root, Func<bool> isCurrent, CancellationToken token) : IDisposable
{
    private IDisposable? _lease;
    public bool IsHeld => _lease != null;
    public async Task AcquireAsync()
    {
        var acquired = await LibraryWriteLock.AcquireAsync(root, token);
        try
        {
            if (!isCurrent()) throw new OperationCanceledException("文件库已切换或关闭。");
            var operations = LibraryPaths.Internal(root, ".operations");
            if (Directory.Exists(operations) && Directory.EnumerateFiles(operations, "*.json").Any())
                throw new IOException("库中有待恢复操作，请重新打开库完成恢复后再同步。");
            _lease = acquired;
        }
        catch { acquired.Dispose(); throw; }
    }

    public async Task<T> ReadAsync<T>(Func<Task<T>> read)
    {
        _lease?.Dispose();
        _lease = null;
        try { return await read(); }
        finally { await AcquireAsync(); }
    }

    public void Dispose() { _lease?.Dispose(); _lease = null; }
}
