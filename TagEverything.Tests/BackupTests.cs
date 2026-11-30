using System.IO.Compression;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Services;

namespace TagEverything.Tests;

public class BackupTests
{
    [Fact]
    public async Task BackupExportAndRestore_AreConsistentAndRestoreItselfCanBeReversed()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        var record = await library.Operations.ImportAsync(library.Root, await library.SourceAsync("original bytes"), ["original"]);
        var service = new LibraryBackupService();
        var backup = Path.Combine(library.Root, "backup.tagbackup");
        var export = Path.Combine(library.Root, "tags.json");
        await new SimilarityFeedbackService().DismissAsync(library.Root, "left", "right");
        await service.CreateAsync(library.Root, backup);
        await service.ExportTagsAsync(library.Root, export);
        using (var json = JsonDocument.Parse(await File.ReadAllTextAsync(export)))
        {
            var file = json.RootElement.GetProperty("Files")[0];
            Assert.Equal(record.Hash, file.GetProperty("Hash").GetString());
            Assert.Equal("original", file.GetProperty("Tags")[0].GetString());
            Assert.False(file.TryGetProperty("Thumbnail", out _));
        }
        using (var archive = ZipFile.OpenRead(backup)) Assert.DoesNotContain(archive.Entries, e => e.FullName == record.RelativePath);
        await using (var db = library.Open()) await db.Tags.ExecuteUpdateAsync(s => s.SetProperty(t => t.Name, "changed"));
        var previous = await service.RestoreAsync(library.Root, backup);
        Assert.True(File.Exists(previous));
        await using (var db = library.Open()) Assert.Equal("original", (await db.Tags.SingleAsync()).Name);
        Assert.Contains(SimilarityFeedbackService.PairKey("left", "right"), await new SimilarityFeedbackService().ReadAsync(library.Root));
        Assert.Equal("original bytes", await File.ReadAllTextAsync(Path.Combine(library.Root, record.RelativePath)));
        await service.RestoreAsync(library.Root, previous);
        await using (var db = library.Open()) Assert.Equal("changed", (await db.Tags.SingleAsync()).Name);
    }

    [Fact]
    public async Task Restore_RollsBackDatabaseWhenFeedbackCannotBeReplaced()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var library = new TestLibrary(); await library.InitializeAsync();
        await library.Operations.ImportAsync(library.Root, await library.SourceAsync(), ["original"]);
        var feedback = new SimilarityFeedbackService(); await feedback.DismissAsync(library.Root, "a", "b");
        var backup = Path.Combine(library.Root, "snapshot.tagbackup");
        var service = new LibraryBackupService(); await service.CreateAsync(library.Root, backup);
        await feedback.DismissAsync(library.Root, "c", "d");
        await using (var db = library.Open()) await db.Tags.ExecuteUpdateAsync(s => s.SetProperty(t => t.Name, "current"));
        using (var held = new FileStream(Path.Combine(library.Root, "TagEverythingData", "similarity-feedback.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var error = await Record.ExceptionAsync(() => service.RestoreAsync(library.Root, backup));
            Assert.True(error is IOException or UnauthorizedAccessException);
        }
        await using var current = library.Open();
        Assert.Equal("current", (await current.Tags.SingleAsync()).Name);
        Assert.Contains(SimilarityFeedbackService.PairKey("c", "d"), await feedback.ReadAsync(library.Root));
    }

    [Fact]
    public async Task InvalidOrCanceledBackups_DoNotReplaceExistingFilesOrDatabase()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        await library.Operations.ImportAsync(library.Root, await library.SourceAsync(), ["keep"]);
        var invalid = Path.Combine(library.Root, "invalid.tagbackup");
        using (var archive = ZipFile.Open(invalid, ZipArchiveMode.Create))
        {
            using (var stream = archive.CreateEntry("manifest.json").Open()) JsonSerializer.Serialize(stream, new BackupManifest(1, DateTime.UtcNow, library.Root, false));
            using var writer = new StreamWriter(archive.CreateEntry("library.db").Open()); writer.Write("not a database");
        }
        var service = new LibraryBackupService();
        await Assert.ThrowsAnyAsync<Exception>(() => service.RestoreAsync(library.Root, invalid));
        await using (var db = library.Open()) Assert.Equal("keep", (await db.Tags.SingleAsync()).Name);
        var existing = Path.Combine(library.Root, "existing.tagbackup"); await File.WriteAllTextAsync(existing, "existing");
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.CreateAsync(library.Root, existing, canceled.Token));
        Assert.Equal("existing", await File.ReadAllTextAsync(existing));
        await Assert.ThrowsAsync<IOException>(() => service.ExportTagsAsync(library.Root, Path.Combine(library.Root, "TagEverythingData", "library.db")));
    }
}
