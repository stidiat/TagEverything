using ImageMagick;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Data;
using TagEverything.Core.Services;

namespace TagEverything.Tests;

public class WalMaintenanceTests
{
    [Fact]
    public async Task FullGeneration_TruncatesExistingWalAndPreservesData()
    {
        await using var library = new TestLibrary();
        await library.InitializeAsync();
        await using var keeper = new SqliteConnection(LibraryDbContext.CreateConnectionString(library.Root));
        await keeper.OpenAsync();
        var context = await library.SourceAsync();
        context.Thumbnail = new byte[512 * 1024];
        context.PreviewImagesData = new byte[2 * 1024 * 1024];
        var record = await library.Operations.ImportAsync(library.Root, context, ["keep"]);
        var wal = keeper.DataSource + "-wal";
        Assert.True(File.Exists(wal) && new FileInfo(wal).Length > 0);

        using var monitor = new LibraryMonitorService(library.Root);
        try
        {
            for (var i = 0; i < 3; i++)
            {
                await monitor.ReconcileAsync(true, null);
                Assert.Equal(0, new FileInfo(wal).Length);
            }
            await using var db = library.Open();
            var saved = await db.Files.Include(f => f.Tags).SingleAsync();
            Assert.Equal(record.Hash, saved.Hash);
            Assert.Equal("keep", Assert.Single(saved.Tags).Name);
            Assert.Null(saved.Thumbnail);
            Assert.Null(saved.PreviewImagesData);
            using var check = keeper.CreateCommand();
            check.CommandText = "PRAGMA integrity_check";
            Assert.Equal("ok", await check.ExecuteScalarAsync());
        }
        finally { await monitor.StopAsync(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullGeneration_SkipsIdenticalResultsButRepairsChangedPreviews(bool image)
    {
        await using var library = new TestLibrary();
        await library.InitializeAsync();
        var path = Path.Combine(library.Root, image ? "image.png" : "file.txt");
        if (image)
        {
            using var pixels = new MagickImage("gradient:red-black", new MagickReadSettings { Width = 90, Height = 80 });
            pixels.Write(path);
        }
        else await File.WriteAllTextAsync(path, "content");
        var context = await new ImportAnalysisService(new(), new()).AnalyzeAsync(path);
        context.RegisterInPlace = true;
        await library.Operations.ImportAsync(library.Root, context, ["keep"]);

        using var monitor = new LibraryMonitorService(library.Root);
        try
        {
            await monitor.ReconcileAsync(true, null);
            await using var db = library.Open();
            // Observe actual row writes, including writes whose values did not change.
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TABLE ScanWrites (Count INTEGER NOT NULL);
                INSERT INTO ScanWrites VALUES (0);
                CREATE TRIGGER CountScanWrites AFTER UPDATE ON Files
                BEGIN UPDATE ScanWrites SET Count = Count + 1; END;
                """);
            for (var i = 0; i < 3; i++) await monitor.ReconcileAsync(true, null);
            Assert.Equal(0, await db.Database.SqlQueryRaw<int>("SELECT Count AS Value FROM ScanWrites").SingleAsync());

            // Metadata and hashes stay identical; either BLOB alone must still be repaired.
            await db.Files.ExecuteUpdateAsync(s => s.SetProperty(f => f.Thumbnail, new byte[] { 1, 2, 3 }));
            await monitor.ReconcileAsync(true, null);
            Assert.Equal(context.Thumbnail, (await db.Files.AsNoTracking().SingleAsync()).Thumbnail);
            await db.Files.ExecuteUpdateAsync(s => s.SetProperty(f => f.PreviewImagesData, new byte[] { 4, 5, 6 }));
            await monitor.ReconcileAsync(true, null);
            Assert.Equal(context.PreviewImagesData, (await db.Files.AsNoTracking().SingleAsync()).PreviewImagesData);
        }
        finally { await monitor.StopAsync(); }
    }

    [Fact]
    public async Task FullGeneration_DefersTruncationForActiveReaderThenReclaimsWal()
    {
        await using var library = new TestLibrary();
        await library.InitializeAsync();
        await library.Operations.ImportAsync(library.Root, await library.SourceAsync(), ["keep"]);
        await using var reader = new SqliteConnection(LibraryDbContext.CreateConnectionString(library.Root));
        await reader.OpenAsync();
        using var monitor = new LibraryMonitorService(library.Root);
        try
        {
            await monitor.ReconcileAsync(true, null);
            using (var snapshot = reader.BeginTransaction(deferred: true))
            {
                using var query = reader.CreateCommand();
                query.Transaction = snapshot;
                query.CommandText = "SELECT Hash FROM Files";
                var originalHash = await query.ExecuteScalarAsync();
                await using (var db = library.Open())
                    await db.Files.ExecuteUpdateAsync(s => s.SetProperty(f => f.MetadataJson, "{\"stale\":true}"));

                await monitor.ReconcileAsync(true, null).WaitAsync(TimeSpan.FromSeconds(5));
                var wal = reader.DataSource + "-wal";
                var retainedBytes = new FileInfo(wal).Length;
                Assert.True(retainedBytes > 0);
                await monitor.ReconcileAsync(true, null).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(retainedBytes, new FileInfo(wal).Length);
                Assert.Equal(originalHash, await query.ExecuteScalarAsync());
                snapshot.Rollback();
            }
            await monitor.ReconcileAsync(true, null);
            Assert.Equal(0, new FileInfo(reader.DataSource + "-wal").Length);
        }
        finally { await monitor.StopAsync(); }
    }
}
