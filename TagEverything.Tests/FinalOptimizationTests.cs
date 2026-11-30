using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Services;

namespace TagEverything.Tests;

public class FinalOptimizationTests
{
    private sealed class InlineProgress(Action<BackupProgress> action) : IProgress<BackupProgress>
    {
        public void Report(BackupProgress value) => action(value);
    }

    [Fact]
    public async Task TagFiltersFollowIdentityThroughNameSwapAndMerge()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        var a = await library.Operations.ImportAsync(library.Root, await library.SourceAsync("a"), ["A"]);
        var b = await library.Operations.ImportAsync(library.Root, await library.SourceAsync("b"), ["B"]);
        var tags = await new TagSummaryService().ReadAsync(library.Root);
        var edits = new TagEditSession(tags.Select(t => (t.Id, t.Name)));
        var service = new TagService();
        var aId = tags.Single(t => t.Name == "A").Id; var bId = tags.Single(t => t.Name == "B").Id;
        edits.Record(await service.RenameOrMergeAsync(library.Root, aId, "temporary"));
        edits.Record(await service.RenameOrMergeAsync(library.Root, bId, "A"));
        edits.Record(await service.RenameOrMergeAsync(library.Root, aId, "B"));
        Assert.Equal("B", edits.Resolve("a")); Assert.Equal("A", edits.Resolve("B"));
        await using var db = library.Open();
        Assert.Equal(a.Id, (await db.Files.SingleAsync(f => f.Tags.Any(t => t.Name == edits.Resolve("A")))).Id);
        edits.Record(await service.RenameOrMergeAsync(library.Root, aId, "A"));
        edits.Record(await service.RenameOrMergeAsync(library.Root, bId, "final"));
        Assert.Equal("final", edits.Resolve("A")); Assert.Equal("final", edits.Resolve("B"));
        Assert.Equal("typed-filter", edits.Resolve("typed-filter"));
        Assert.Equal(2, await db.Files.CountAsync(f => f.Tags.Any(t => t.Name == "final")));
        Assert.NotEqual(a.Id, b.Id);
    }

    [Fact]
    public async Task MaintenanceFindsEntriesThatExpireAfterInitialSweepAndStopsCleanly()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        using var maintenance = new LibraryMaintenanceService(library.Operations, TimeSpan.FromMilliseconds(40));
        maintenance.Start(library.Root); await maintenance.Completion;
        async Task<string> AddExpiredAsync(string content)
        {
            var file = await library.Operations.ImportAsync(library.Root, await library.SourceAsync(content), []);
            await library.Operations.DeleteAsync(library.Root, [file]);
            var batch = (await library.Operations.ListDeletedAsync(library.Root)).Single();
            var path = Path.Combine(library.Root, "TagEverythingData", ".recycle", batch.Id + ".json");
            var operation = JsonSerializer.Deserialize<LibraryOperation>(await File.ReadAllTextAsync(path))!;
            using (await LibraryWriteLock.AcquireAsync(library.Root))
                await File.WriteAllTextAsync(path, JsonSerializer.Serialize(operation with { DeletedAtUtc = DateTime.UtcNow.AddDays(-31) }));
            return path;
        }
        var first = await AddExpiredAsync("first");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (File.Exists(first)) await Task.Delay(25, deadline.Token);
        await maintenance.StopAsync();
        var second = await AddExpiredAsync("second");
        await Task.Delay(150);
        Assert.True(File.Exists(second));
        maintenance.Dispose(); Assert.Throws<ObjectDisposedException>(() => maintenance.Start(library.Root));
    }

    [Theory]
    [InlineData("创建数据库快照")]
    [InlineData("压缩备份")]
    public async Task CanceledBackupPreservesPreviousExport(string stage)
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        await library.Operations.ImportAsync(library.Root, await library.SourceAsync(), ["keep"]);
        var destination = Path.Combine(library.Root, "existing.tagbackup"); await File.WriteAllTextAsync(destination, "previous");
        using var stop = new CancellationTokenSource();
        var seen = false;
        var progress = new InlineProgress(p => { if (p.Stage == stage) { seen = true; stop.Cancel(); } });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new LibraryBackupService().CreateAsync(library.Root, destination, stop.Token, progress));
        Assert.True(seen); Assert.Equal("previous", await File.ReadAllTextAsync(destination));
        Assert.Empty(Directory.GetFiles(library.Root, "*.tmp"));
        await using var db = library.Open(); Assert.Equal("keep", (await db.Tags.SingleAsync()).Name);
    }

    [Theory]
    [InlineData("解压备份数据库")]
    [InlineData("核验文件内容")]
    [InlineData("核验文件字节")]
    [InlineData("准备回滚快照")]
    public async Task CanceledRestoreNeverChangesLiveDatabase(string stage)
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        await library.Operations.ImportAsync(library.Root, await library.SourceAsync(new string('x', 3 * 1024 * 1024)), ["original"]);
        var service = new LibraryBackupService(); var archive = Path.Combine(library.Root, "snapshot.tagbackup");
        await service.CreateAsync(library.Root, archive);
        await using (var db = library.Open()) await db.Tags.ExecuteUpdateAsync(s => s.SetProperty(t => t.Name, "current"));
        using var stop = new CancellationTokenSource(); var seen = false;
        var progress = new InlineProgress(p =>
        {
            if (p.Stage == stage || (stage == "核验文件字节" && p.Detail?.Contains("字节") == true)) { seen = true; stop.Cancel(); }
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RestoreAsync(library.Root, archive, stop.Token, progress));
        Assert.True(seen);
        await using var current = library.Open(); Assert.Equal("current", (await current.Tags.SingleAsync()).Name);
    }

    [Fact]
    public async Task CancellationAtCriticalCommitDoesNotInterruptRestore()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        await library.Operations.ImportAsync(library.Root, await library.SourceAsync(), ["original"]);
        var service = new LibraryBackupService(); var archive = Path.Combine(library.Root, "snapshot.tagbackup");
        await service.CreateAsync(library.Root, archive);
        await using (var db = library.Open()) await db.Tags.ExecuteUpdateAsync(s => s.SetProperty(t => t.Name, "current"));
        using var stop = new CancellationTokenSource(); var critical = false;
        var progress = new InlineProgress(p => { if (!p.CanCancel) { critical = true; stop.Cancel(); } });
        var rollback = await service.RestoreAsync(library.Root, archive, stop.Token, progress);
        Assert.True(critical); Assert.True(File.Exists(rollback));
        await using var current = library.Open(); Assert.Equal("original", (await current.Tags.SingleAsync()).Name);
    }

    [Fact]
    public async Task InsufficientSpaceRejectsBackupAndRestoreBeforeReplacingAnything()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        await library.Operations.ImportAsync(library.Root, await library.SourceAsync(), ["original"]);
        var archive = Path.Combine(library.Root, "snapshot.tagbackup"); await new LibraryBackupService().CreateAsync(library.Root, archive);
        var before = await File.ReadAllBytesAsync(archive);
        var service = new LibraryBackupService(_ => 0);
        Assert.Contains("空间不足", (await Assert.ThrowsAsync<IOException>(() => service.CreateAsync(library.Root, archive))).Message);
        Assert.Equal(before, await File.ReadAllBytesAsync(archive));
        await using (var db = library.Open()) await db.Tags.ExecuteUpdateAsync(s => s.SetProperty(t => t.Name, "current"));
        await Assert.ThrowsAsync<IOException>(() => service.PreviewRestoreAsync(library.Root, archive));
        await Assert.ThrowsAsync<IOException>(() => service.RestoreAsync(library.Root, archive));
        await using var current = library.Open(); Assert.Equal("current", (await current.Tags.SingleAsync()).Name);
    }

    [Fact]
    public async Task ExportProtectionQueriesUseIndexes()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        await using var db = library.Open(); await db.Database.OpenConnectionAsync();
        foreach (var (query, index) in new[]
        {
            ("SELECT Id FROM Files WHERE FileIdentity='identity'", "IX_Files_FileIdentity"),
            ("SELECT Id FROM Files WHERE RelativePath COLLATE NOCASE='path'", "IX_Files_RelativePath_NoCase")
        })
        {
            using var command = db.Database.GetDbConnection().CreateCommand(); command.CommandText = "EXPLAIN QUERY PLAN " + query;
            await using var reader = await command.ExecuteReaderAsync(); Assert.True(await reader.ReadAsync());
            Assert.Contains(index, reader.GetString(3)); Assert.Contains("SEARCH", reader.GetString(3));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExportStillProtectsUnicodeCaseAndLegacyPathSpellings(bool missing)
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var library = new TestLibrary(); await library.InitializeAsync();
        var name = "Ä-资料.txt";
        var path = Path.Combine(library.Root, name);
        if (!missing) await File.WriteAllTextAsync(path, "keep");
        await using (var db = library.Open())
        {
            db.Files.Add(new() { RelativePath = "./" + name, OriginalName = name, IsMissing = missing });
            await db.SaveChangesAsync();
        }
        var service = new LibraryBackupService();
        var destination = Path.Combine(library.Root, name.ToLowerInvariant());
        await Assert.ThrowsAsync<IOException>(() => service.ExportTagsAsync(library.Root, destination));
        await Assert.ThrowsAsync<IOException>(() => service.CreateAsync(library.Root, destination));
        if (!missing) Assert.Equal("keep", await File.ReadAllTextAsync(path));
        else Assert.False(File.Exists(path));
    }
}
