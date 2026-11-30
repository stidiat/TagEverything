using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Data;
using TagEverything.Core.Services;

namespace TagEverything.Tests;

public class RecycleTests
{
    [Fact]
    public async Task Undo_ReassignsConflictingIdsWithoutChangingExistingRecords()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        var record = await library.Operations.ImportAsync(library.Root, await library.SourceAsync(), ["restored"]);
        await library.Operations.DeleteAsync(library.Root, [record]);
        var batch = Assert.Single(await library.Operations.ListDeletedAsync(library.Root));
        await using (var db = library.Open())
        {
            db.Files.Add(new() { Id = record.Id, OriginalName = "newer.txt", RelativePath = "newer.txt", Hash = "unrelated" });
            await db.SaveChangesAsync();
        }
        await library.Operations.RestoreDeletedAsync(library.Root, batch.Id);
        await using var current = library.Open();
        Assert.Equal("unrelated", (await current.Files.SingleAsync(f => f.Id == record.Id)).Hash);
        var restored = await current.Files.Include(f => f.Tags).SingleAsync(f => f.Hash == record.Hash);
        Assert.NotEqual(record.Id, restored.Id); Assert.Equal("restored", Assert.Single(restored.Tags).Name);
        Assert.Equal("content", await File.ReadAllTextAsync(Path.Combine(library.Root, restored.RelativePath)));
    }

    [Fact]
    public async Task DeleteAndUndo_PreserveFilesMetadataThumbnailsAndTagsAcrossRecovery()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        var context = await library.SourceAsync("restore me"); context.Thumbnail = [1, 2, 3];
        var first = await library.Operations.ImportAsync(library.Root, context, ["keep", "shared"]);
        var second = await library.Operations.ImportAsync(library.Root, context, ["other", "shared"]);
        await library.Operations.DeleteAsync(library.Root, [first, second]);
        var batch = Assert.Single(await library.Operations.ListDeletedAsync(library.Root)); Assert.Equal(2, batch.Count);
        Assert.DoesNotContain(await library.Operations.RecoverAsync(library.Root), s => s.Contains("未知暂存"));
        await library.Operations.RestoreDeletedAsync(library.Root, batch.Id);
        await using var db = library.Open();
        var records = await db.Files.Include(f => f.Tags).OrderBy(f => f.Id).ToListAsync();
        Assert.Equal(new[] { first.Id, second.Id }, records.Select(f => f.Id));
        Assert.Equal(first.AddedAt, records[0].AddedAt); Assert.Equal(new byte[] { 1, 2, 3 }, records[0].Thumbnail);
        Assert.Equal(new[] { "keep", "shared" }, records[0].Tags.Select(t => t.Name).Order());
        foreach (var record in records) Assert.Equal("restore me", await File.ReadAllTextAsync(Path.Combine(library.Root, record.RelativePath)));
        Assert.Empty(await library.Operations.ListDeletedAsync(library.Root));
    }

    [Fact]
    public async Task Undo_RefusesOccupiedPathAndModifiedTrash()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        var record = await library.Operations.ImportAsync(library.Root, await library.SourceAsync(), ["keep"]);
        await library.Operations.DeleteAsync(library.Root, [record]);
        var batch = Assert.Single(await library.Operations.ListDeletedAsync(library.Root));
        var path = Path.Combine(library.Root, record.RelativePath); await File.WriteAllTextAsync(path, "new occupant");
        await Assert.ThrowsAsync<IOException>(() => library.Operations.RestoreDeletedAsync(library.Root, batch.Id));
        Assert.Equal("new occupant", await File.ReadAllTextAsync(path));
        File.Delete(path);
        var staged = Directory.GetFiles(Path.Combine(library.Root, "TagEverythingData", ".trash")).Single();
        await File.WriteAllTextAsync(staged, "tampered");
        await Assert.ThrowsAsync<IOException>(() => library.Operations.RestoreDeletedAsync(library.Root, batch.Id));
        Assert.Equal("tampered", await File.ReadAllTextAsync(staged));
        Assert.False(File.Exists(path)); Assert.Single(await library.Operations.ListDeletedAsync(library.Root));
    }

    private sealed class FailSave(string root) : LibraryDbContext(root)
    {
        public override Task<int> SaveChangesAsync(CancellationToken token = default) => throw new IOException("simulated failure");
    }

    [Fact]
    public async Task FailedUndoRollsFilesBack_AndInterruptedUndoRecovers()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        var record = await library.Operations.ImportAsync(library.Root, await library.SourceAsync(), ["keep"]);
        await library.Operations.DeleteAsync(library.Root, [record]);
        var batch = Assert.Single(await library.Operations.ListDeletedAsync(library.Root));
        await Assert.ThrowsAsync<IOException>(() => new LibraryOperationsService(root => new FailSave(root)).RestoreDeletedAsync(library.Root, batch.Id));
        Assert.False(File.Exists(Path.Combine(library.Root, record.RelativePath)));
        Assert.Single(await library.Operations.ListDeletedAsync(library.Root));

        var manifest = Path.Combine(library.Root, "TagEverythingData", ".recycle", batch.Id + ".json");
        var operation = JsonSerializer.Deserialize<LibraryOperation>(await File.ReadAllTextAsync(manifest))!;
        var staged = Path.Combine(library.Root, "TagEverythingData", ".trash", operation.Files.Single().StagedName);
        File.Move(staged, Path.Combine(library.Root, record.RelativePath));
        LibraryOperationsService.WriteJournal(library.Root, operation with { Kind = "restore" });
        await library.Operations.RecoverAsync(library.Root);
        Assert.True(File.Exists(staged)); Assert.False(File.Exists(Path.Combine(library.Root, record.RelativePath)));
        await library.Operations.RestoreDeletedAsync(library.Root, batch.Id);
        Assert.True(File.Exists(Path.Combine(library.Root, record.RelativePath)));
    }

    [Fact]
    public async Task ExpirationPurgesOnlyVerifiedExpiredFiles_AndMissingRecordsCanBeUndone()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        var record = await library.Operations.ImportAsync(library.Root, await library.SourceAsync(), ["keep"]);
        await library.Operations.DeleteAsync(library.Root, [record]);
        var batch = Assert.Single(await library.Operations.ListDeletedAsync(library.Root));
        var manifest = Path.Combine(library.Root, "TagEverythingData", ".recycle", batch.Id + ".json");
        var operation = JsonSerializer.Deserialize<LibraryOperation>(await File.ReadAllTextAsync(manifest))!;
        await File.WriteAllTextAsync(manifest, JsonSerializer.Serialize(operation with { DeletedAtUtc = DateTime.UtcNow.AddDays(-31) }));
        await library.Operations.PurgeDeletedAsync(library.Root);
        Assert.Empty(await library.Operations.ListDeletedAsync(library.Root));
        Assert.Empty(Directory.GetFiles(Path.Combine(library.Root, "TagEverythingData", ".trash")));

        record = await library.Operations.ImportAsync(library.Root, await library.SourceAsync(), ["missing"]);
        await using (var db = library.Open()) await db.Files.Where(f => f.Id == record.Id).ExecuteUpdateAsync(s => s.SetProperty(f => f.IsMissing, true));
        record.IsMissing = true;
        await library.Operations.DeleteAsync(library.Root, [record]);
        batch = Assert.Single(await library.Operations.ListDeletedAsync(library.Root));
        await library.Operations.RestoreDeletedAsync(library.Root, batch.Id);
        await using var restored = library.Open();
        var missing = await restored.Files.Include(f => f.Tags).SingleAsync();
        Assert.True(missing.IsMissing); Assert.Equal("missing", Assert.Single(missing.Tags).Name);
        Assert.True(File.Exists(Path.Combine(library.Root, record.RelativePath)));
    }
}
