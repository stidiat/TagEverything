using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Models;
using TagEverything.Core.Services;

namespace TagEverything.Tests;

public class EmptyRecycleBinTests
{
    private static string Manifest(TestLibrary library, string id) =>
        Path.Combine(library.Root, "TagEverythingData", ".recycle", id + ".json");

    private static async Task<LibraryOperation> ReadAsync(TestLibrary library, string id) =>
        JsonSerializer.Deserialize<LibraryOperation>(await File.ReadAllTextAsync(Manifest(library, id)))!;

    private static string Staged(TestLibrary library, OperationFile file) =>
        Path.Combine(library.Root, "TagEverythingData", ".trash", file.StagedName);

    [Fact]
    public async Task ClearsAllPagesAndRetentionAgesWithoutTouchingActiveFiles()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        var context = await library.SourceAsync();
        var kept = await library.Operations.ImportAsync(library.Root, context, ["keep"]);
        var first = await library.Operations.ImportAsync(library.Root, context, ["deleted"]);
        var second = await library.Operations.ImportAsync(library.Root, context, ["deleted"]);
        var records = Enumerable.Range(0, 52).Select(i => new FileRecord
        {
            OriginalName = $"missing-{i}.txt", RelativePath = $"missing-{i}.txt", IsMissing = true,
            Thumbnail = [1, 2, 3], PreviewImagesData = [4, 5, 6]
        }).ToList();
        await using (var db = library.Open()) { db.Files.AddRange(records); await db.SaveChangesAsync(); }
        records.AddRange([first, second]);
        await library.Operations.DeleteAsync(library.Root, records.Take(27).ToArray());
        await library.Operations.DeleteAsync(library.Root, records.Skip(27).ToArray());
        var batches = await library.Operations.ListDeletedAsync(library.Root);
        var old = await ReadAsync(library, batches[0].Id);
        await File.WriteAllTextAsync(Manifest(library, batches[0].Id),
            JsonSerializer.Serialize(old with { DeletedAtUtc = DateTime.UtcNow.AddDays(-31) }));
        Assert.Equal(2, (await library.Operations.ListDeletedFilesPageAsync(library.Root)).TotalPages);

        Assert.Equal(54, await library.Operations.EmptyRecycleBinAsync(library.Root, batches.Select(b => b.Id).ToArray()));

        Assert.Empty((await library.Operations.ListDeletedFilesPageAsync(library.Root)).Files);
        Assert.Empty(Directory.GetFiles(Path.Combine(library.Root, "TagEverythingData", ".trash")));
        Assert.Empty(Directory.GetFiles(Path.Combine(library.Root, "TagEverythingData", ".recycle")));
        Assert.Equal("content", await File.ReadAllTextAsync(Path.Combine(library.Root, kept.RelativePath)));
        await using var current = library.Open();
        var remaining = await current.Files.Include(f => f.Tags).SingleAsync();
        Assert.Equal(kept.Id, remaining.Id);
        Assert.Equal("keep", Assert.Single(remaining.Tags).Name);
    }

    [Fact]
    public async Task ConfirmationSnapshotPreservesRestoredFilesAndNewDeletionBatches()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        var context = await library.SourceAsync();
        var first = await library.Operations.ImportAsync(library.Root, context, ["first"]);
        var second = await library.Operations.ImportAsync(library.Root, context, ["second"]);
        await library.Operations.DeleteAsync(library.Root, [first]);
        var confirmed = Assert.Single(await library.Operations.ListDeletedAsync(library.Root));
        await library.Operations.RestoreDeletedAsync(library.Root, confirmed.Id);
        await library.Operations.DeleteAsync(library.Root, [second]);

        Assert.Equal(0, await library.Operations.EmptyRecycleBinAsync(library.Root, [confirmed.Id]));

        var recycled = Assert.Single((await library.Operations.ListDeletedFilesPageAsync(library.Root)).Files);
        Assert.Equal(second.Id, recycled.RecordId);
        Assert.Equal("content", await File.ReadAllTextAsync(Path.Combine(library.Root, first.RelativePath)));
        await library.Operations.RestoreDeletedAsync(library.Root, recycled.BatchId);
        Assert.Equal("content", await File.ReadAllTextAsync(Path.Combine(library.Root, second.RelativePath)));
    }

    [Fact]
    public async Task ModifiedTrashIsPreservedAndCompletedDeletionsAreRemovedFromTheManifest()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        var context = await library.SourceAsync();
        var first = await library.Operations.ImportAsync(library.Root, context, []);
        var second = await library.Operations.ImportAsync(library.Root, context, []);
        await library.Operations.DeleteAsync(library.Root, [first, second]);
        var batch = Assert.Single(await library.Operations.ListDeletedAsync(library.Root));
        var operation = await ReadAsync(library, batch.Id);
        var items = operation.Files.ToDictionary(f => f.RecordId);
        var lastId = operation.Records!.Last().File.Id;
        var previousId = operation.Records!.First().File.Id;
        await File.WriteAllTextAsync(Staged(library, items[lastId]), "changed by another program");
        await File.WriteAllTextAsync(Path.Combine(library.Root, items[previousId].RelativePath), "new occupant");

        await Assert.ThrowsAsync<IOException>(() => library.Operations.EmptyRecycleBinAsync(library.Root, [batch.Id]));

        Assert.False(File.Exists(Staged(library, items[previousId])));
        Assert.Equal("new occupant", await File.ReadAllTextAsync(Path.Combine(library.Root, items[previousId].RelativePath)));
        Assert.Equal("changed by another program", await File.ReadAllTextAsync(Staged(library, items[lastId])));
        var remaining = Assert.Single((await library.Operations.ListDeletedFilesPageAsync(library.Root)).Files);
        Assert.Equal(lastId, remaining.RecordId);
        Assert.Single((await ReadAsync(library, batch.Id)).Records!);
    }

    [Fact]
    public async Task CancelingPartWayLeavesOnlyUnprocessedFilesRestorable()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        var context = await library.SourceAsync();
        var first = await library.Operations.ImportAsync(library.Root, context, ["restore"]);
        var second = await library.Operations.ImportAsync(library.Root, context, ["restore"]);
        await library.Operations.DeleteAsync(library.Root, [first, second]);
        var batch = Assert.Single(await library.Operations.ListDeletedAsync(library.Root));
        using var stop = new CancellationTokenSource();
        var progress = new InlineProgress<OperationProgress>(_ => stop.Cancel());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            library.Operations.EmptyRecycleBinAsync(library.Root, [batch.Id], progress, stop.Token));

        var remaining = Assert.Single((await library.Operations.ListDeletedFilesPageAsync(library.Root)).Files);
        await library.Operations.RestoreDeletedAsync(library.Root, batch.Id);
        Assert.Equal("content", await File.ReadAllTextAsync(Path.Combine(library.Root, remaining.RelativePath)));
        await using var current = library.Open();
        Assert.Equal(remaining.RecordId, (await current.Files.SingleAsync()).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidSelectionOrPendingJournalPreventsAnyDeletion(bool pendingJournal)
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        var record = await library.Operations.ImportAsync(library.Root, await library.SourceAsync(), []);
        await library.Operations.DeleteAsync(library.Root, [record]);
        var batch = Assert.Single(await library.Operations.ListDeletedAsync(library.Root));
        var operation = await ReadAsync(library, batch.Id);
        var ids = new[] { batch.Id, "../invalid" };
        if (pendingJournal)
        {
            LibraryOperationsService.WriteJournal(library.Root, new("register", []));
            ids = [batch.Id];
        }

        await Assert.ThrowsAsync<IOException>(() => library.Operations.EmptyRecycleBinAsync(library.Root, ids));

        Assert.Equal("content", await File.ReadAllTextAsync(Staged(library, Assert.Single(operation.Files))));
        Assert.Single((await library.Operations.ListDeletedFilesPageAsync(library.Root)).Files);
    }
}
