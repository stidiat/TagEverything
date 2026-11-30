using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TagEverything.Core.Models;
using TagEverything.Core.Services;

namespace TagEverything.Tests;

public class FileCatalogTests
{
    [Theory]
    [InlineData(FileSortField.Name, false)]
    [InlineData(FileSortField.Name, true)]
    [InlineData(FileSortField.Size, false)]
    [InlineData(FileSortField.Size, true)]
    [InlineData(FileSortField.FileType, false)]
    [InlineData(FileSortField.FileType, true)]
    [InlineData(FileSortField.CreationTime, false)]
    [InlineData(FileSortField.CreationTime, true)]
    public async Task Sort_IsGlobalStableAndCombinedWithFilters(FileSortField sort, bool descending)
    {
        await using var library = new TestLibrary();
        await library.InitializeAsync();
        await using var db = library.Open();
        var tag = new Tag { Name = "keep" };
        var records = Enumerable.Range(0, 213).Select(i => new FileRecord
        {
            OriginalName = $"sample-{212 - i:D3}" + (i % 3 == 0 ? ".tar.gz" : i % 3 == 1 ? ".JPG" : ""),
            Size = i % 11,
            AddedAt = DateTime.UnixEpoch.AddMinutes(i),
            FileCreationTime = DateTime.UnixEpoch.AddDays(i % 7),
            Tags = { tag }, Thumbnail = [1, 2, 3]
        }).ToList();
        db.Files.AddRange(records);
        db.Files.Add(new FileRecord { OriginalName = "sample-excluded.txt", Size = long.MaxValue });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // All name/extension fixtures are ASCII, matching SQLite NOCASE ordering.
        Func<FileRecord, IComparable> key = sort switch
        {
            FileSortField.Name => f => f.OriginalName.ToUpperInvariant(),
            FileSortField.Size => f => f.Size,
            FileSortField.FileType => f => f.FileExtension.ToUpperInvariant(),
            _ => f => f.FileCreationTime
        };
        var ordered = descending ? records.OrderByDescending(key).ThenByDescending(f => f.Id)
            : records.OrderBy(key).ThenBy(f => f.Id);
        var actual = new List<FileRecord>();
        for (var page = 1; page <= 3; page++)
        {
            var result = await new FileCatalogService().LoadPageAsync(db, "sample", ["keep"], page,
                sortBy: sort, descending: descending);
            Assert.Equal(213, result.TotalFiles);
            Assert.Equal(3, result.TotalPages);
            Assert.All(result.Files, f => Assert.Null(f.Thumbnail));
            actual.AddRange(result.Files);
        }
        Assert.Equal(ordered.Select(f => f.Id), actual.Select(f => f.Id));
    }

    [Fact]
    public async Task Migration_BackfillsExtensionsAndPreservesExistingRecordsAndTags()
    {
        await using var library = new TestLibrary();
        await using var db = library.Open();
        var migrator = db.Database.GetService<IMigrator>();
        await migrator.MigrateAsync("20261106000100_TrackFileAvailability");
        var names = new[] { "archive.tar.gz", "README", ".config", "trailing.", "图像.é", "PHOTO.JPG" };
        for (var i = 0; i < names.Length; i++)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO Files (Id, OriginalName, SavedName, RelativePath, Size, Hash, PHash, IsVideo,
                                   AddedAt, FileCreationTime, FileModificationTime, MetadataJson, IsMissing)
                VALUES ({i + 1}, {names[i]}, {names[i]}, {names[i]}, 0, {"hash" + i}, 0, 0,
                        '2026-11-30', '2026-11-30', '2026-11-30', '', 0)
                """);
        await db.Database.ExecuteSqlRawAsync("INSERT INTO Tags (Id, Name) VALUES (1, 'keep'); INSERT INTO FileTags (FilesId, TagsId) VALUES (1, 1);");
        await db.Database.MigrateAsync();
        var files = await db.Files.Include(f => f.Tags).OrderBy(f => f.Id).ToListAsync();
        Assert.Equal(names, files.Select(f => f.OriginalName));
        Assert.Equal(new[] { "gz", "", "config", "", "é", "JPG" }, files.Select(f => f.FileExtension));
        Assert.Equal("É", files[4].FileType);
        Assert.Equal("keep", Assert.Single(files[0].Tags).Name);
        Assert.False(db.Database.HasPendingModelChanges());
    }
}
