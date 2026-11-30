using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Models;
using TagEverything.Core.Services;

namespace TagEverything.Tests;

public class LibraryOptimizationTests
{
    [Fact]
    public async Task InvalidSummaryCacheDoesNotBlockListingOrRestoration()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        await using var outside = new TestLibrary(); Directory.CreateDirectory(outside.Root);
        FileRecord record;
        await using (var db = library.Open())
        {
            record = new() { OriginalName = "missing.txt", RelativePath = "missing.txt", IsMissing = true };
            db.Files.Add(record); await db.SaveChangesAsync();
        }
        await library.Operations.DeleteAsync(library.Root, [record]);
        var batch = Assert.Single(await library.Operations.ListDeletedAsync(library.Root));
        var summary = Path.Combine(library.Root, "TagEverythingData", ".recycle", batch.Id + ".summary");
        var external = Path.Combine(outside.Root, "unrelated.txt"); await File.WriteAllTextAsync(external, "keep");
        File.Delete(summary); File.CreateSymbolicLink(summary, external);
        try
        {
            Assert.Single(await library.Operations.ListDeletedAsync(library.Root));
            await library.Operations.RestoreDeletedAsync(library.Root, batch.Id);
            Assert.Empty(await library.Operations.ListDeletedAsync(library.Root));
            Assert.Equal("keep", await File.ReadAllTextAsync(external));
        }
        finally { File.Delete(summary); }
    }

    [Fact]
    public async Task SummaryCacheTracksTagRelationsAndRestoreButIgnoresFileMetadata()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        var first = await library.Operations.ImportAsync(library.Root, await library.SourceAsync("first"), ["alpha", "shared"]);
        await library.Operations.ImportAsync(library.Root, await library.SourceAsync("second"), ["beta", "shared"]);
        var summaries = new TagSummaryService();
        var initial = await summaries.ReadAsync(library.Root);
        Assert.Same(initial, await summaries.ReadAsync(library.Root));
        await using (var db = library.Open()) await db.Files.ExecuteUpdateAsync(s => s.SetProperty(f => f.MetadataJson, "{\"note\":1}"));
        Assert.Same(initial, await summaries.ReadAsync(library.Root));
        var tags = new TagService();
        await tags.RenameOrMergeAsync(library.Root, initial.Single(t => t.Name == "alpha").Id, "renamed");
        var renamed = await summaries.ReadAsync(library.Root);
        Assert.NotSame(initial, renamed); Assert.Contains(renamed, t => t.Name == "renamed");
        await tags.RenameOrMergeAsync(library.Root, renamed.Single(t => t.Name == "renamed").Id, "SHARED");
        var merged = await summaries.ReadAsync(library.Root);
        Assert.Equal(2, merged.Single(t => t.Name == "shared").Count);
        await using (var db = library.Open())
            Assert.Equal("shared", Assert.Single((await db.Files.Include(f => f.Tags).SingleAsync(f => f.Id == first.Id)).Tags).Name);
        await tags.RenameOrMergeAsync(library.Root, merged.Single(t => t.Name == "shared").Id, "SHARED");
        var backup = Path.Combine(library.Root, "tags.tagbackup"); await new LibraryBackupService().CreateAsync(library.Root, backup);
        var before = await summaries.ReadAsync(library.Root);
        await tags.RenameOrMergeAsync(library.Root, before.Single(t => t.Name == "SHARED").Id, "changed");
        Assert.Contains(await summaries.ReadAsync(library.Root), t => t.Name == "changed");
        await new LibraryBackupService().RestoreAsync(library.Root, backup);
        var restored = await summaries.ReadAsync(library.Root);
        Assert.NotSame(before, restored); Assert.Contains(restored, t => t.Name == "SHARED");
        await Assert.ThrowsAsync<ArgumentException>(() => tags.RenameOrMergeAsync(library.Root, first.Id, "invalid name"));
    }

    [Fact]
    public async Task CatalogCombinesTypeSizeDatesTagsAndTextBeforePaging()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        await using var db = library.Open();
        var day = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        var keep = new Tag { Name = "keep" };
        db.Files.AddRange(
            new FileRecord { OriginalName = "report-A.TxT", Size = 1048576, FileCreationTime = day, Tags = { keep } },
            new FileRecord { OriginalName = "report-B.txt", Size = 2097152, FileCreationTime = day.AddDays(1), Tags = { keep } },
            new FileRecord { OriginalName = "report-C.txt", Size = 2097152, FileCreationTime = day },
            new FileRecord { OriginalName = "report.pdf", Size = 1572864, FileCreationTime = day, Tags = { keep } },
            new FileRecord { OriginalName = "report-large.txt", Size = 3145728, FileCreationTime = day, Tags = { keep } },
            new FileRecord { OriginalName = "README", Size = 0 });
        await db.SaveChangesAsync();
        var options = new FileSearchOptions(".TXT", 1048576, 2097152, day, day.AddDays(1));
        var result = await new FileCatalogService().LoadPageAsync(db, "report", ["keep"], 99, filters: options);
        Assert.Equal("report-A.TxT", Assert.Single(result.Files).OriginalName); Assert.Equal(1, result.TotalFiles); Assert.Equal(1, result.Page);
        Assert.Equal("README", (await new FileCatalogService().LoadPageAsync(db, null, [], 1, filters: new(""))).Files.Single().OriginalName);
    }

    [Fact]
    public async Task MediaFieldsUpdateAutomaticallyAndCandidatePlanUsesIndex()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        await using var db = library.Open();
        db.Files.Add(new FileRecord { IsVideo = true, MetadataJson = "{\"Duration\":100,\"DHashes\":[\"F\",\"F\",\"F\"]}" });
        await db.SaveChangesAsync();
        var file = await db.Files.AsNoTracking().SingleAsync();
        Assert.Equal(100, file.MediaDurationSeconds); Assert.True(file.HasVisualFeatures); Assert.Contains("F", file.VisualHashesJson!);
        await db.Files.ExecuteUpdateAsync(s => s.SetProperty(f => f.MetadataJson, "invalid JSON"));
        file = await db.Files.AsNoTracking().SingleAsync(); Assert.Null(file.MediaDurationSeconds); Assert.False(file.HasVisualFeatures);
        await db.Database.OpenConnectionAsync();
        using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN SELECT Id FROM Files WHERE IsMissing=0 AND IsVideo=1 AND HasVisualFeatures=1 AND MediaDurationSeconds BETWEEN 80 AND 120";
        using var reader = await command.ExecuteReaderAsync();
        var plans = new List<string>(); while (await reader.ReadAsync()) plans.Add(reader.GetString(3));
        Assert.Contains(plans, p => p.Contains("IX_Files_IsMissing_IsVideo_HasVisualFeatures_MediaDurationSeconds"));
    }

    [Fact]
    public async Task RecyclePagesUseSummariesAndMaintenanceYieldsBetweenChunks()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        List<FileRecord> records;
        await using (var db = library.Open())
        {
            records = Enumerable.Range(0, 52).Select(i => new FileRecord { OriginalName = $"missing-{i}.txt", RelativePath = $"missing-{i}.txt", IsMissing = true, Thumbnail = [1, 2, 3] }).ToList();
            db.Files.AddRange(records); await db.SaveChangesAsync();
        }
        foreach (var record in records) await library.Operations.DeleteAsync(library.Root, [record]);
        var page = await library.Operations.ListDeletedPageAsync(library.Root);
        Assert.Equal(52, page.TotalBatches); Assert.Equal(50, page.Batches.Count); Assert.Equal(2, page.TotalPages);
        Assert.Equal(2, (await library.Operations.ListDeletedPageAsync(library.Root, 2)).Batches.Count);
        var directory = Path.Combine(library.Root, "TagEverythingData", ".recycle");
        var batch = page.Batches[0];
        var manifest = Path.Combine(directory, batch.Id + ".json");
        File.Delete(Path.Combine(directory, batch.Id + ".summary"));
        var json = JsonNode.Parse(await File.ReadAllTextAsync(manifest))!;
        json["Records"]![0]!["File"]!["Thumbnail"] = "not valid base64";
        await File.WriteAllTextAsync(manifest, json.ToJsonString());
        Assert.Equal(52, (await library.Operations.ListDeletedPageAsync(library.Root)).TotalBatches);
        Assert.DoesNotContain("Thumbnail", await File.ReadAllTextAsync(Path.Combine(directory, batch.Id + ".summary")));
        json["Records"]![0]!["File"]!["Thumbnail"] = "AQID";
        await File.WriteAllTextAsync(manifest, json.ToJsonString());
        foreach (var path in Directory.GetFiles(directory, "*.json"))
        {
            var operation = JsonSerializer.Deserialize<LibraryOperation>(await File.ReadAllTextAsync(path))!;
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(operation with { DeletedAtUtc = DateTime.UtcNow.AddDays(-31) }));
        }
        Assert.Equal(1, await library.Operations.PurgeDeletedBatchAsync(library.Root, 1));
        Assert.Equal(51, (await library.Operations.ListDeletedPageAsync(library.Root)).TotalBatches);
        using var maintenance = new LibraryMaintenanceService(library.Operations);
        using (await LibraryWriteLock.AcquireAsync(library.Root))
        { maintenance.Start(library.Root); Assert.False(maintenance.Completion.IsCompleted); }
        await maintenance.Completion.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Empty(await library.Operations.ListDeletedAsync(library.Root));
        await maintenance.StopAsync();
    }

    [Fact]
    public async Task CacheBoundsPendingLoadsAndCancelsAbandonedWork()
    {
        var cache = new AsyncLruCache<string, string>(4, 100, (_, value) => value.Length, 1);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        var first = cache.GetAsync("first", async token => { entered.SetResult(token); await Task.Delay(Timeout.Infinite, token); return "never"; }, stop.Token);
        var shared = await entered.Task;
        Assert.Equal(1, cache.PendingCount);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.GetAsync("second", () => Task.FromResult("full")));
        stop.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.True(shared.IsCancellationRequested); Assert.Equal(0, cache.PendingCount);
        Assert.Equal("available", await cache.GetAsync("second", () => Task.FromResult("available")));
    }
}
