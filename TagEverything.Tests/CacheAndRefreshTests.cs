using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Services;

namespace TagEverything.Tests;

public class CacheAndRefreshTests
{
    [Fact]
    public async Task Cache_EvictsLeastRecentlyUsedAndHonorsByteBudget()
    {
        var cache = new AsyncLruCache<string, byte[]>(2, 5, (_, value) => value.Length);
        var reads = new Dictionary<string, int>();
        Task<byte[]> Read(string key, int size) => cache.GetAsync(key, () =>
        { reads[key] = reads.GetValueOrDefault(key) + 1; return Task.FromResult(new byte[size]); });
        await Read("a", 2); await Read("b", 2); await Read("a", 2); await Read("c", 3);
        Assert.Equal(2, cache.Count); Assert.Equal(5, cache.Bytes);
        await Read("a", 2); Assert.Equal(1, reads["a"]);
        await Read("b", 1); Assert.Equal(2, reads["b"]);
        await Read("oversized", 10); Assert.InRange(cache.Bytes, 0, 5); Assert.Equal(2, cache.Count);
    }

    [Fact]
    public async Task Cache_SharesLoadsAndSeparatesWaiterCancellationFromInvalidation()
    {
        var cache = new AsyncLruCache<string, string>(2, 100, (_, value) => value.Length);
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loads = 0;
        Task<string> Load() { loads++; return completion.Task; }
        using var cancellation = new CancellationTokenSource();
        var first = cache.GetAsync("key", Load, cancellation.Token);
        var second = cache.GetAsync("key", Load);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Equal(1, loads);
        completion.SetResult("shared"); Assert.Equal("shared", await second);

        cache.Clear();
        var stale = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var previous = cache.GetAsync("key", () => stale.Task);
        cache.Clear();
        Assert.Equal("new", await cache.GetAsync("key", () => Task.FromResult("new")));
        stale.SetResult("old"); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => previous);
        Assert.Equal("new", await cache.GetAsync("key", () => throw new Exception("Should be cached")));
        cache.Clear();
        await Assert.ThrowsAsync<IOException>(() => cache.GetAsync("key", () => Task.FromException<string>(new IOException("failure"))));
        Assert.Equal("retry", await cache.GetAsync("key", () => Task.FromResult("retry")));
    }

    [Fact]
    public async Task OrdinaryRefreshSkipsUnchangedContent_DeepRefreshFindsSameSizeTimestampChanges()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        var path = Path.Combine(library.Root, "file.txt"); await File.WriteAllTextAsync(path, "aaaa");
        var context = await new ImportAnalysisService(new(), new()).AnalyzeAsync(path); context.RegisterInPlace = true;
        var record = await library.Operations.ImportAsync(library.Root, context, []);
        // Change the bytes before monitoring starts, so no Changed event forces analysis.
        await File.WriteAllTextAsync(path, "bbbb"); File.SetLastWriteTimeUtc(path, context.LastWriteTime);
        using var fresh = new LibraryMonitorService(library.Root);
        try
        {
            var progress = new List<LibraryScanProgress>();
            await fresh.ReconcileAsync(false, new InlineProgress<LibraryScanProgress>(progress.Add));
            await using (var db = library.Open()) Assert.Equal(record.Hash, (await db.Files.SingleAsync()).Hash);
            await fresh.ReconcileAsync(true, new InlineProgress<LibraryScanProgress>(progress.Add));
            await using (var db = library.Open()) Assert.Equal(await new HashService().CalculateSha256Async(path), (await db.Files.SingleAsync()).Hash);
            Assert.Contains(progress, p => p.Stage == "全量生成" && p.Total == 1);
            Assert.Equal(100, progress.Last().Percent);
            using var canceled = new CancellationTokenSource(); canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fresh.ReconcileAsync(true, null, canceled.Token));
        }
        finally { await fresh.StopAsync(); }
    }
}
