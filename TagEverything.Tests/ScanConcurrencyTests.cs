using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Services;

namespace TagEverything.Tests;

public class ScanConcurrencyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScanYieldsToWritersAndDoesNotOverwriteAChangedOrDeletedSnapshot(bool deleteAnalyzedFile)
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        var source = await library.SourceAsync();
        var first = await library.Operations.ImportAsync(library.Root, source, ["keep"]);
        var second = await library.Operations.ImportAsync(library.Root, source, ["delete"]);
        var deleted = deleteAnalyzedFile ? first : second;
        var retained = deleteAnalyzedFile ? second : first;
        var media = new PausingMedia();
        using var monitor = new LibraryMonitorService(library.Root, new(new(), media));
        Task? scan = null;
        try
        {
            await monitor.ReconcileAsync(false, null);
            media.Pause = true;
            scan = monitor.ReconcileAsync(true, null);
            await media.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using (await LibraryWriteLock.AcquireAsync(library.Root, timeout.Token))
            {
                await using var db = library.Open();
                await db.Files.Where(f => f.Id == retained.Id).ExecuteUpdateAsync(s => s.SetProperty(f => f.MetadataJson, "{\"concurrent\":true}"));
            }
            await library.Operations.DeleteAsync(library.Root, [deleted], timeout.Token);
            var imported = await library.Operations.ImportAsync(library.Root, source, ["new"], token: timeout.Token);
            media.Resume.TrySetResult();
            await scan;
            await monitor.StopAsync();
            await using var result = library.Open();
            Assert.Equal("{\"concurrent\":true}", (await result.Files.SingleAsync(f => f.Id == retained.Id)).MetadataJson);
            Assert.False(await result.Files.AnyAsync(f => f.Id == deleted.Id));
            Assert.True(await result.Files.AnyAsync(f => f.Id == imported.Id && !f.IsMissing));
            Assert.DoesNotContain(Path.Combine(library.Root, imported.RelativePath), monitor.UntrackedFiles);
        }
        finally { media.Resume.TrySetResult(); if (scan != null) await scan; await monitor.StopAsync(); }
    }

    [Fact]
    public async Task ScanRechecksPendingOperationsAfterYieldingAndReleasesTheWriteLock()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        var record = await library.Operations.ImportAsync(library.Root, await library.SourceAsync(), []);
        var media = new PausingMedia();
        using var monitor = new LibraryMonitorService(library.Root, new(new(), media));
        Task? scan = null;
        string? pending = null;
        try
        {
            await monitor.ReconcileAsync(false, null);
            media.Pause = true;
            scan = monitor.ReconcileAsync(true, null);
            await media.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using (await LibraryWriteLock.AcquireAsync(library.Root))
            {
                var directory = Path.Combine(library.Root, "TagEverythingData", ".operations"); Directory.CreateDirectory(directory);
                pending = Path.Combine(directory, "pending.json"); await File.WriteAllTextAsync(pending, "{}");
            }
            media.Resume.TrySetResult();
            var error = await Assert.ThrowsAsync<IOException>(() => scan);
            Assert.Contains("待恢复", error.Message);
            scan = null;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var lease = await LibraryWriteLock.AcquireAsync(library.Root, timeout.Token);
            await using var db = library.Open();
            Assert.Equal(record.MetadataJson, (await db.Files.SingleAsync()).MetadataJson);
        }
        finally
        {
            media.Resume.TrySetResult();
            if (scan != null) { try { await scan; } catch (IOException) { } }
            await monitor.StopAsync();
            if (pending != null) File.Delete(pending);
        }
    }

    private sealed class PausingMedia : MetadataExtractionService
    {
        public bool Pause { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async Task<MediaMetadata> ExtractMetadataWithProbeAsync(string path, bool isVideo, CancellationToken token = default)
        {
            if (Pause) { Entered.TrySetResult(); await Resume.Task.WaitAsync(token); }
            return await base.ExtractMetadataWithProbeAsync(path, isVideo, token);
        }
    }
}
