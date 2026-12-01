using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Data;
using TagEverything.Core.Models;
using TagEverything.Core.Services;

namespace TagEverything.Tests;

public class RecycleFileTests
{
    private static string ManifestPath(TestLibrary library, string id) =>
        Path.Combine(library.Root, "TagEverythingData", ".recycle", id + ".json");

    private static async Task<LibraryOperation> ReadOperationAsync(TestLibrary library, string id) =>
        JsonSerializer.Deserialize<LibraryOperation>(await File.ReadAllTextAsync(ManifestPath(library, id)))!;

    [Theory]
    [InlineData(RecycleSortField.Name, false)]
    [InlineData(RecycleSortField.Name, true)]
    [InlineData(RecycleSortField.OriginalPath, false)]
    [InlineData(RecycleSortField.OriginalPath, true)]
    [InlineData(RecycleSortField.Size, false)]
    [InlineData(RecycleSortField.Size, true)]
    [InlineData(RecycleSortField.DeletedAt, false)]
    [InlineData(RecycleSortField.DeletedAt, true)]
    [InlineData(RecycleSortField.ExpiresAt, false)]
    [InlineData(RecycleSortField.ExpiresAt, true)]
    public async Task SortsWholeRecycleBinBeforePagingAndCalculatesExpiration(RecycleSortField field, bool descending)
    {
        await using var library = new TestLibrary();
        await library.InitializeAsync();
        var records = Enumerable.Range(0, 53).Select(i => new FileRecord
        {
            OriginalName = $"{(i % 2 == 0 ? "file" : "FILE")}-{52 - i:D2}.txt",
            RelativePath = $"folder-{i % 3}/file-{52 - i:D2}.txt", Size = i % 9, IsMissing = true
        }).ToList();
        await using (var db = library.Open()) { db.Files.AddRange(records); await db.SaveChangesAsync(); }
        await library.Operations.DeleteAsync(library.Root, records.Take(26).ToArray());
        await library.Operations.DeleteAsync(library.Root, records.Skip(26).ToArray());
        var batches = await library.Operations.ListDeletedAsync(library.Root);
        for (var i = 0; i < batches.Count; i++)
        {
            var original = await ReadOperationAsync(library, batches[i].Id);
            await File.WriteAllTextAsync(ManifestPath(library, batches[i].Id),
                JsonSerializer.Serialize(original with { DeletedAtUtc = DateTime.UtcNow.Date.AddDays(-2 - i) }));
        }
        var all = (await library.Operations.ListDeletedFilesPageAsync(library.Root, pageSize: 200)).Files;
        Func<RecycledFile, IComparable> key = field switch
        {
            RecycleSortField.Name => f => f.OriginalName,
            RecycleSortField.OriginalPath => f => f.RelativePath,
            RecycleSortField.Size => f => f.Size,
            RecycleSortField.ExpiresAt => f => f.DeletedAtUtc.AddDays(30),
            _ => f => f.DeletedAtUtc
        };
        var comparer = Comparer<IComparable>.Create((a, b) => a is string text && b is string other
            ? StringComparer.OrdinalIgnoreCase.Compare(text, other) : a.CompareTo(b));
        var expected = (descending ? all.OrderByDescending(key, comparer) : all.OrderBy(key, comparer))
            .ThenBy(f => f.BatchId, StringComparer.Ordinal).ThenBy(f => f.RecordId).ToArray();
        var actual = new List<RecycledFile>();
        for (var page = 1; page <= 3; page++)
        {
            var result = await library.Operations.ListDeletedFilesPageAsync(library.Root, page, 20, sortBy: field, descending: descending);
            Assert.Equal(53, result.TotalFiles);
            Assert.Equal(3, result.TotalPages);
            actual.AddRange(result.Files);
        }
        Assert.Equal(expected.Select(f => (f.BatchId, f.RecordId)), actual.Select(f => (f.BatchId, f.RecordId)));
        Assert.All(actual, f => Assert.Equal(f.DeletedAtUtc.AddDays(30).ToLocalTime(), f.ExpiresAt));
    }

    [Fact]
    public async Task ListsAndPaginatesIndividualFilesAndUpgradesOldSummariesWithoutThumbnails()
    {
        await using var library = new TestLibrary();
        await library.InitializeAsync();
        var records = Enumerable.Range(0, 52).Select(i => new FileRecord
        {
            OriginalName = $"missing-{i:D2}.txt", RelativePath = $"missing-{i:D2}.txt",
            Size = i, IsMissing = true, Thumbnail = [1, 2, 3]
        }).ToList();
        await using (var db = library.Open()) { db.Files.AddRange(records); await db.SaveChangesAsync(); }
        await library.Operations.DeleteAsync(library.Root, records);
        var batch = Assert.Single(await library.Operations.ListDeletedAsync(library.Root));
        var summaryPath = Path.ChangeExtension(ManifestPath(library, batch.Id), ".summary");
        var oldSummary = JsonNode.Parse(await File.ReadAllTextAsync(summaryPath))!;
        oldSummary.AsObject().Remove("Entries");
        await File.WriteAllTextAsync(summaryPath, oldSummary.ToJsonString());
        var first = await library.Operations.ListDeletedFilesPageAsync(library.Root);
        Assert.Equal(52, first.TotalFiles);
        Assert.Equal(2, first.TotalPages);
        Assert.Equal(50, first.Files.Count);
        Assert.Equal(records.Take(50).Select(r => r.Id), first.Files.Select(r => r.RecordId));
        Assert.All(first.Files, f => { Assert.Equal(batch.Id, f.BatchId); Assert.True(f.IsMissing); });
        var last = await library.Operations.ListDeletedFilesPageAsync(library.Root, 99);
        Assert.Equal(2, last.Page);
        Assert.Equal(records.Skip(50).Select(r => r.OriginalName), last.Files.Select(r => r.OriginalName));

        File.Delete(summaryPath);
        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(ManifestPath(library, batch.Id)))!;
        manifest["Records"]![0]!["File"]!["Thumbnail"] = "not base64";
        await File.WriteAllTextAsync(ManifestPath(library, batch.Id), manifest.ToJsonString());
        Assert.Equal(52, (await library.Operations.ListDeletedFilesPageAsync(library.Root)).TotalFiles);
        Assert.DoesNotContain("Thumbnail", await File.ReadAllTextAsync(summaryPath));
    }

    [Fact]
    public async Task RestoresOnlySelectedFilesAndPreservesOtherFilesAndDeletionTime()
    {
        await using var library = new TestLibrary();
        await library.InitializeAsync();
        var first = await library.Operations.ImportAsync(library.Root, await library.SourceAsync("first"), ["first"]);
        var context = await library.SourceAsync("second"); context.Thumbnail = [1, 2, 3];
        var second = await library.Operations.ImportAsync(library.Root, context, ["keep", "shared"]);
        var third = await library.Operations.ImportAsync(library.Root, await library.SourceAsync("third"), ["third"]);
        await library.Operations.DeleteAsync(library.Root, [first, second, third]);
        var batch = Assert.Single(await library.Operations.ListDeletedAsync(library.Root));
        var firstPath = Path.Combine(library.Root, first.RelativePath);
        await File.WriteAllTextAsync(firstPath, "occupied");

        await library.Operations.RestoreDeletedFilesAsync(library.Root, batch.Id, [second.Id]);
        var remaining = await library.Operations.ListDeletedFilesPageAsync(library.Root);
        Assert.Equal(new[] { first.Id, third.Id }, remaining.Files.Select(f => f.RecordId));
        Assert.All(remaining.Files, f => Assert.Equal(batch.DeletedAtUtc, f.DeletedAtUtc));
        Assert.Equal("occupied", await File.ReadAllTextAsync(firstPath));
        Assert.False(File.Exists(Path.Combine(library.Root, third.RelativePath)));
        await using (var db = library.Open())
        {
            var restored = await db.Files.Include(f => f.Tags).SingleAsync();
            Assert.Equal(second.Id, restored.Id);
            Assert.Equal(second.AddedAt, restored.AddedAt);
            Assert.Equal(new byte[] { 1, 2, 3 }, restored.Thumbnail);
            Assert.Equal(new[] { "keep", "shared" }, restored.Tags.Select(t => t.Name).Order());
        }
        await Assert.ThrowsAsync<IOException>(() => library.Operations.RestoreDeletedFilesAsync(library.Root, batch.Id, [second.Id]));
        File.Delete(firstPath);
        await library.Operations.RestoreDeletedFilesAsync(library.Root, batch.Id, [first.Id, third.Id]);
        Assert.Empty((await library.Operations.ListDeletedFilesPageAsync(library.Root)).Files);
        Assert.Empty(await library.Operations.ListDeletedAsync(library.Root));
        foreach (var file in new[] { first, second, third }) Assert.True(File.Exists(Path.Combine(library.Root, file.RelativePath)));
    }

    private sealed class FailSave(string root) : LibraryDbContext(root)
    {
        public override Task<int> SaveChangesAsync(CancellationToken token = default) => throw new IOException("simulated failure");
    }

    [Fact]
    public async Task PartialRestoreFailureAndInterruptedMoveLeaveEntireRecycleManifestIntact()
    {
        await using var library = new TestLibrary();
        await library.InitializeAsync();
        var first = await library.Operations.ImportAsync(library.Root, await library.SourceAsync("one"), ["one"]);
        var second = await library.Operations.ImportAsync(library.Root, await library.SourceAsync("two"), ["two"]);
        await library.Operations.DeleteAsync(library.Root, [first, second]);
        var batch = Assert.Single(await library.Operations.ListDeletedAsync(library.Root));
        var failing = new LibraryOperationsService(root => new FailSave(root));
        await Assert.ThrowsAsync<IOException>(() => failing.RestoreDeletedFilesAsync(library.Root, batch.Id, [first.Id]));
        Assert.False(File.Exists(Path.Combine(library.Root, first.RelativePath)));
        Assert.Equal(2, (await library.Operations.ListDeletedFilesPageAsync(library.Root)).TotalFiles);

        var original = await ReadOperationAsync(library, batch.Id);
        var selected = original.Files.Single(f => f.RecordId == first.Id);
        var staged = Path.Combine(library.Root, "TagEverythingData", ".trash", selected.StagedName);
        File.Move(staged, Path.Combine(library.Root, first.RelativePath));
        LibraryOperationsService.WriteJournal(library.Root, original with
        {
            Kind = "restore", Files = [selected], Records = original.Records!.Where(r => r.File.Id == first.Id).ToList(),
            RestoredRecordIds = [first.Id]
        });
        Assert.DoesNotContain(await library.Operations.RecoverAsync(library.Root), s => s.Contains("待处理"));
        Assert.True(File.Exists(staged));
        Assert.False(File.Exists(Path.Combine(library.Root, first.RelativePath)));
        Assert.Equal(2, (await library.Operations.ListDeletedFilesPageAsync(library.Root)).TotalFiles);
    }

    [Fact]
    public async Task CommittedPartialRestoreRecoveryIsIdempotentWithReassignedRecordIds()
    {
        await using var library = new TestLibrary();
        await library.InitializeAsync();
        var first = await library.Operations.ImportAsync(library.Root, await library.SourceAsync("one"), ["one"]);
        var second = await library.Operations.ImportAsync(library.Root, await library.SourceAsync("two"), ["two"]);
        await library.Operations.DeleteAsync(library.Root, [first, second]);
        var batch = Assert.Single(await library.Operations.ListDeletedAsync(library.Root));
        var original = await ReadOperationAsync(library, batch.Id);
        await using (var db = library.Open())
        {
            db.Files.Add(new FileRecord { Id = first.Id, OriginalName = "other.txt", RelativePath = "other.txt", Hash = "other" });
            await db.SaveChangesAsync();
        }
        await library.Operations.RestoreDeletedFilesAsync(library.Root, batch.Id, [first.Id]);
        FileRecord restored;
        await using (var db = library.Open()) restored = await db.Files.AsNoTracking().SingleAsync(f => f.Hash == first.Hash);
        Assert.NotEqual(first.Id, restored.Id);
        var journal = original with
        {
            Kind = "restore", Records = [new(restored, ["one"])], RestoredRecordIds = [first.Id],
            Files = original.Files.Where(f => f.RecordId == first.Id).Select(f => f with { RecordId = restored.Id }).ToList()
        };
        // Simulate a crash after the database commit but before the recycle manifest was rewritten.
        await File.WriteAllTextAsync(ManifestPath(library, batch.Id), JsonSerializer.Serialize(original));
        LibraryOperationsService.WriteJournal(library.Root, journal);
        Assert.DoesNotContain(await library.Operations.RecoverAsync(library.Root), s => s.Contains("待处理"));
        Assert.Equal(second.Id, Assert.Single((await library.Operations.ListDeletedFilesPageAsync(library.Root)).Files).RecordId);
        // Replaying cleanup after the manifest was already rewritten must leave the remaining file alone.
        LibraryOperationsService.WriteJournal(library.Root, journal);
        Assert.DoesNotContain(await library.Operations.RecoverAsync(library.Root), s => s.Contains("待处理"));
        Assert.Equal(second.Id, Assert.Single((await library.Operations.ListDeletedFilesPageAsync(library.Root)).Files).RecordId);
        await library.Operations.RestoreDeletedFilesAsync(library.Root, batch.Id, [second.Id]);
        Assert.Empty(await library.Operations.ListDeletedAsync(library.Root));
        await using var current = library.Open();
        Assert.Equal("other", (await current.Files.SingleAsync(f => f.Id == first.Id)).Hash);
        Assert.Equal(3, await current.Files.CountAsync());
    }

    [Fact]
    public async Task MissingFileRecordsCanBeRestoredIndividuallyAndExpiredRemainderIsPurged()
    {
        await using var library = new TestLibrary();
        await library.InitializeAsync();
        var records = new[]
        {
            new FileRecord { OriginalName = "one.txt", RelativePath = "one.txt", IsMissing = true, Tags = { new() { Name = "keep" } } },
            new FileRecord { OriginalName = "two.txt", RelativePath = "two.txt", IsMissing = true }
        };
        await using (var db = library.Open()) { db.Files.AddRange(records); await db.SaveChangesAsync(); }
        await library.Operations.DeleteAsync(library.Root, records);
        var batch = Assert.Single(await library.Operations.ListDeletedAsync(library.Root));
        await library.Operations.RestoreDeletedFilesAsync(library.Root, batch.Id, [records[0].Id]);
        await using (var db = library.Open())
        {
            var restored = await db.Files.Include(f => f.Tags).SingleAsync();
            Assert.True(restored.IsMissing);
            Assert.Equal("keep", Assert.Single(restored.Tags).Name);
        }
        var remainder = await ReadOperationAsync(library, batch.Id);
        await File.WriteAllTextAsync(ManifestPath(library, batch.Id), JsonSerializer.Serialize(remainder with { DeletedAtUtc = DateTime.UtcNow.AddDays(-31) }));
        await Assert.ThrowsAsync<IOException>(() => library.Operations.RestoreDeletedFilesAsync(library.Root, batch.Id, [records[1].Id]));
        await library.Operations.PurgeDeletedAsync(library.Root);
        Assert.Empty((await library.Operations.ListDeletedFilesPageAsync(library.Root)).Files);
        await using var current = library.Open();
        Assert.Equal(records[0].Id, (await current.Files.SingleAsync()).Id);
    }
}
