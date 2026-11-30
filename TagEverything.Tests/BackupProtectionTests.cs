using System.Runtime.InteropServices;
using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Services;

namespace TagEverything.Tests;

public class BackupProtectionTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ExportRejectsManagedPathsIncludingMissingRecords(bool archive, bool missing)
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        var record = await library.Operations.ImportAsync(library.Root, await library.SourceAsync("original"), ["keep"]);
        var path = Path.Combine(library.Root, record.RelativePath);
        if (missing)
        {
            File.Delete(path);
            await using var db = library.Open();
            await db.Files.ExecuteUpdateAsync(s => s.SetProperty(f => f.IsMissing, true));
        }
        var target = Path.Combine(library.Root, "TagEverythingData", "..", record.RelativePath);
        if (OperatingSystem.IsWindows()) target = target.ToUpperInvariant();
        var service = new LibraryBackupService();
        await Assert.ThrowsAsync<IOException>(() => archive ? service.CreateAsync(library.Root, target) : service.ExportTagsAsync(library.Root, target));
        Assert.Equal(!missing, File.Exists(path));
        if (!missing) Assert.Equal("original", await File.ReadAllTextAsync(path));
        await using var current = library.Open();
        Assert.Equal(record.Hash, (await current.Files.SingleAsync()).Hash);
        Assert.Empty(Directory.GetFiles(library.Root, "*.tmp"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ExportRejectsHardLinkAliasesEvenWithMissingOrStaleIdentity(bool archive, bool stale)
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var library = new TestLibrary(); await library.InitializeAsync();
        var record = await library.Operations.ImportAsync(library.Root, await library.SourceAsync("original"), []);
        await using (var db = library.Open()) await db.Files.ExecuteUpdateAsync(s => s.SetProperty(f => f.FileIdentity, stale ? "stale-identity" : null));
        var alias = Path.Combine(library.Root, "alias.json");
        Assert.True(CreateHardLink(alias, Path.Combine(library.Root, record.RelativePath), IntPtr.Zero), $"Hard link error {Marshal.GetLastWin32Error()}");
        var service = new LibraryBackupService();
        await Assert.ThrowsAsync<IOException>(() => archive ? service.CreateAsync(library.Root, alias) : service.ExportTagsAsync(library.Root, alias));
        Assert.Equal("original", await File.ReadAllTextAsync(alias));
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(library.Root, record.RelativePath)));
    }

    [Fact]
    public async Task ExportRejectsDirectoryAliasesToInternalData_AndAllowsReplacingOrdinaryExports()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        await using var outside = new TestLibrary(); Directory.CreateDirectory(outside.Root);
        var record = await library.Operations.ImportAsync(library.Root, await library.SourceAsync("original"), ["keep"]);
        var alias = Path.Combine(outside.Root, "data-alias");
        Directory.CreateSymbolicLink(alias, Path.Combine(library.Root, "TagEverythingData"));
        var service = new LibraryBackupService();
        try
        {
            await Assert.ThrowsAnyAsync<IOException>(() => service.ExportTagsAsync(library.Root, Path.Combine(alias, "library.db")));
            await Assert.ThrowsAnyAsync<IOException>(() => service.CreateAsync(library.Root, Path.Combine(alias, "library.db")));
        }
        finally { Directory.Delete(alias); }
        var export = Path.Combine(library.Root, "export.json");
        await File.WriteAllTextAsync(export, "old export");
        await service.ExportTagsAsync(library.Root, export);
        Assert.Contains(record.Hash, await File.ReadAllTextAsync(export));
        var archive = Path.Combine(outside.Root, "existing.tagbackup");
        await File.WriteAllTextAsync(archive, "old archive");
        await service.CreateAsync(library.Root, archive);
        Assert.Equal(1, (await service.PreviewRestoreAsync(library.Root, archive)).MatchingFiles);
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(library.Root, record.RelativePath)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForeignBackupBindsOnlyMatchingContentAndRemainsSafeAfterRefresh(bool deep)
    {
        await using var source = new TestLibrary(); await source.InitializeAsync();
        await using var target = new TestLibrary(); await target.InitializeAsync();
        var analysis = new ImportAnalysisService(new(), new());
        foreach (var root in new[] { source.Root, target.Root })
        foreach (var name in new[] { "different.txt", "matching.txt", "missing.txt" })
        {
            if (root == target.Root && name == "missing.txt") continue;
            var path = Path.Combine(root, name);
            await File.WriteAllTextAsync(path, name == "different.txt" ? (root == source.Root ? "content-A" : "content-B") : name);
            File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch.AddDays(100));
            var context = await analysis.AnalyzeAsync(path); context.RegisterInPlace = true;
            await source.Operations.ImportAsync(root, context, [root == source.Root ? "tag-A" : "tag-B"]);
        }
        string? matchingIdentity;
        await using (var db = target.Open()) matchingIdentity = (await db.Files.SingleAsync(f => f.OriginalName == "matching.txt")).FileIdentity;
        var service = new LibraryBackupService();
        var archive = Path.Combine(source.Root, "source.tagbackup"); await service.CreateAsync(source.Root, archive);
        var preview = await service.PreviewRestoreAsync(target.Root, archive);
        Assert.Equal(source.Root, preview.Manifest.LibraryPath);
        Assert.Equal(3, preview.TotalFiles); Assert.Equal(1, preview.MatchingFiles); Assert.Equal(1, preview.DifferentFiles); Assert.Equal(1, preview.MissingFiles);
        await using (var db = target.Open()) Assert.Equal("tag-B", (await db.Tags.SingleAsync()).Name);
        await service.RestoreAsync(target.Root, archive);
        using var monitor = new LibraryMonitorService(target.Root);
        try { await monitor.ReconcileAsync(deep, null); }
        finally { await monitor.StopAsync(); }
        await using var restored = target.Open();
        var different = await restored.Files.Include(f => f.Tags).SingleAsync(f => f.OriginalName == "different.txt");
        Assert.True(different.IsMissing); Assert.Null(different.FileIdentity);
        Assert.Equal("tag-A", Assert.Single(different.Tags).Name);
        var actualHash = await new HashService().CalculateSha256Async(Path.Combine(target.Root, "different.txt"));
        Assert.NotEqual(actualHash, different.Hash);
        Assert.False(await restored.Files.AnyAsync(f => !f.IsMissing && f.Hash == actualHash));
        Assert.True((await restored.Files.SingleAsync(f => f.OriginalName == "missing.txt")).IsMissing);
        var matched = await restored.Files.SingleAsync(f => f.OriginalName == "matching.txt");
        Assert.False(matched.IsMissing); Assert.Equal(matchingIdentity, matched.FileIdentity);
        Assert.Equal("content-B", await File.ReadAllTextAsync(Path.Combine(target.Root, "different.txt")));
    }

    [Fact]
    public async Task RestoreRechecksContentAfterPreview_AndKeepsLinkedFilesUnavailable()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        await using var outside = new TestLibrary(); Directory.CreateDirectory(outside.Root);
        var record = await library.Operations.ImportAsync(library.Root, await library.SourceAsync("before"), ["keep"]);
        var archive = Path.Combine(library.Root, "snapshot.tagbackup");
        var service = new LibraryBackupService(); await service.CreateAsync(library.Root, archive);
        Assert.Equal(1, (await service.PreviewRestoreAsync(library.Root, archive)).MatchingFiles);
        var path = Path.Combine(library.Root, record.RelativePath);
        await File.WriteAllTextAsync(path, "edited"); File.SetLastWriteTimeUtc(path, record.FileModificationTime);
        await service.RestoreAsync(library.Root, archive);
        await using (var db = library.Open()) Assert.True((await db.Files.SingleAsync()).IsMissing);
        Assert.Equal("edited", await File.ReadAllTextAsync(path));
        var external = Path.Combine(outside.Root, "external.txt"); File.Move(path, external);
        File.CreateSymbolicLink(path, external);
        try
        {
            Assert.Equal(1, (await service.PreviewRestoreAsync(library.Root, archive)).UnavailableFiles);
            await service.RestoreAsync(library.Root, archive);
            await using var db = library.Open(); Assert.True((await db.Files.SingleAsync()).IsMissing);
            Assert.Equal("edited", await File.ReadAllTextAsync(external));
        }
        finally { File.Delete(path); }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string fileName, string existingFile, IntPtr security);
}
