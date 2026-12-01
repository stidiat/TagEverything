using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TagEverything.Core.Models;
using TagEverything.Core.Services;

namespace TagEverything.Tests;

public class FileExtensionSummaryTests
{
    [Fact]
    public async Task ListsWholeLibraryTypesWithCaseInsensitiveDeduplication()
    {
        await using var library = new TestLibrary();
        await library.InitializeAsync();
        await using var db = library.Open();
        db.Files.AddRange(Enumerable.Range(0, 205).Select(i => new FileRecord { OriginalName = $"photo-{i}.jpg" }));
        db.Files.AddRange(new FileRecord { OriginalName = "other.JPG" },
            new FileRecord { OriginalName = "image.PnG" }, new FileRecord { OriginalName = "archive.tar.gz" },
            new FileRecord { OriginalName = "README" }, new FileRecord { OriginalName = "missing.pdf", IsMissing = true });
        await db.SaveChangesAsync();

        var service = new FileExtensionSummaryService();
        var extensions = await service.ReadAsync(library.Root);
        Assert.Equal(new[] { "", "GZ", "JPG", "PDF", "PNG" }, extensions);
        Assert.Same(extensions, await service.ReadAsync(library.Root));

        await db.Database.OpenConnectionAsync();
        using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + db.Files
            .Select(f => EF.Functions.Collate(f.FileExtension, "NOCASE")).Distinct().ToQueryString();
        using var reader = await command.ExecuteReaderAsync();
        var plans = new List<string>();
        while (await reader.ReadAsync()) plans.Add(reader.GetString(3));
        Assert.Contains(plans, p => p.Contains("COVERING INDEX IX_Files_FileExtension_NoCase_Id"));
        Assert.DoesNotContain(plans, p => p.Contains("TEMP B-TREE"));
    }

    [Fact]
    public async Task CacheTracksInsertRenameAndDeleteButIgnoresMetadataChanges()
    {
        await using var library = new TestLibrary();
        await library.InitializeAsync();
        var service = new FileExtensionSummaryService();
        Assert.Empty(await service.ReadAsync(library.Root));
        await using var db = library.Open();
        var file = new FileRecord { OriginalName = "photo.jpg" };
        db.Files.Add(file);
        await db.SaveChangesAsync();
        var initial = await service.ReadAsync(library.Root);
        Assert.Equal(new[] { "JPG" }, initial);

        file.Size = 123;
        file.OriginalName = "renamed.JPG";
        await db.SaveChangesAsync();
        Assert.Same(initial, await service.ReadAsync(library.Root));
        file.OriginalName = "renamed.png";
        await db.SaveChangesAsync();
        Assert.Equal(new[] { "PNG" }, await service.ReadAsync(library.Root));
        file.OriginalName = "README";
        await db.SaveChangesAsync();
        Assert.Equal(new[] { "" }, await service.ReadAsync(library.Root));
        db.Files.Remove(file);
        await db.SaveChangesAsync();
        Assert.Empty(await service.ReadAsync(library.Root));
    }

    [Fact]
    public async Task CacheSeparatesLibrariesAndInvalidatesAfterBackupRestore()
    {
        await using var first = new TestLibrary();
        await first.InitializeAsync();
        await using var second = new TestLibrary();
        await second.InitializeAsync();
        await first.Operations.ImportAsync(first.Root, await first.SourceAsync("first"), []);
        await using (var db = second.Open())
        {
            db.Files.Add(new FileRecord { OriginalName = "photo.jpg" });
            await db.SaveChangesAsync();
        }
        var service = new FileExtensionSummaryService();
        var original = await service.ReadAsync(first.Root);
        Assert.Equal(new[] { "TXT" }, original);
        Assert.Equal(new[] { "JPG" }, await service.ReadAsync(second.Root));
        Assert.Same(original, await service.ReadAsync(first.Root));

        var backup = Path.Combine(first.Root, "extensions.tagbackup");
        var backups = new LibraryBackupService();
        await backups.CreateAsync(first.Root, backup);
        await using (var db = first.Open())
        {
            db.Files.Add(new FileRecord { OriginalName = "extra.png" });
            await db.SaveChangesAsync();
        }
        Assert.Equal(new[] { "PNG", "TXT" }, await service.ReadAsync(first.Root));
        await backups.RestoreAsync(first.Root, backup);
        var restored = await service.ReadAsync(first.Root);
        Assert.Equal(new[] { "TXT" }, restored);
        Assert.NotSame(original, restored);
    }

    [Fact]
    public async Task MigrationPreservesExistingFilesAndSupportsRollback()
    {
        await using var library = new TestLibrary();
        await using var db = library.Open();
        var migrator = db.Database.GetService<IMigrator>();
        await migrator.MigrateAsync("20261201000100_ExportProtectionIndexes");
        // Seed the historical schema without relying on fields added by later models.
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO Files (OriginalName, SavedName, RelativePath, FileExtension, Size, Hash, PHash, IsVideo,
                               AddedAt, FileCreationTime, FileModificationTime, MetadataJson, IsMissing)
            VALUES ('existing.TxT', 'existing.TxT', 'existing.TxT', 'TxT', 0, 'legacy', 0, 0,
                    '2026-12-01', '2026-12-01', '2026-12-01', '', 0)
            """);
        await db.Database.MigrateAsync();
        Assert.Equal(new[] { "TXT" }, await new FileExtensionSummaryService().ReadAsync(library.Root));
        await migrator.MigrateAsync("20261201000100_ExportProtectionIndexes");
        Assert.Equal("existing.TxT", await db.Files.Select(f => f.OriginalName).SingleAsync());
        await db.Database.MigrateAsync();
        Assert.Equal(new[] { "TXT" }, await new FileExtensionSummaryService().ReadAsync(library.Root));
    }
}
