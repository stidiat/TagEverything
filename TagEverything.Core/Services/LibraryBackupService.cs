using System.IO.Compression;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Data;

namespace TagEverything.Core.Services;

public sealed record BackupManifest(int FormatVersion, DateTime CreatedAtUtc, string LibraryPath, bool IncludesContent);
public sealed record BackupRestorePreview(BackupManifest Manifest, int TotalFiles, int MatchingFiles,
    int DifferentFiles, int MissingFiles, int UnavailableFiles);

public sealed partial class LibraryBackupService(Func<string, long>? availableSpace = null)
{
    public async Task CreateAsync(string root, string destination, CancellationToken token = default, IProgress<BackupProgress>? progress = null)
    {
        destination = Path.GetFullPath(destination);
        using var lease = await LibraryWriteLock.AcquireAsync(root, token);
        EnsureReady(root);
        using var directory = HoldExportDirectory(destination);
        await ValidateExportPathAsync(root, destination, token);
        await CreateLockedAsync(root, destination, token, protectExport: true, progress);
    }

    public async Task ExportTagsAsync(string root, string destination, CancellationToken token = default)
    {
        destination = Path.GetFullPath(destination);
        using var lease = await LibraryWriteLock.AcquireAsync(root, token);
        EnsureReady(root);
        using var directory = HoldExportDirectory(destination);
        await ValidateExportPathAsync(root, destination, token);
        await using var db = new LibraryDbContext(root);
        var files = await db.Files.AsNoTracking().OrderBy(f => f.Id).Select(f => new
        {
            f.Id, f.OriginalName, f.RelativePath, f.Hash, f.Size, f.IsMissing,
            Tags = f.Tags.OrderBy(t => t.Name).Select(t => t.Name).ToList()
        }).ToListAsync(token);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew))
            {
                await JsonSerializer.SerializeAsync(output, new { FormatVersion = 1, ExportedAtUtc = DateTime.UtcNow, Files = files },
                    new JsonSerializerOptions { WriteIndented = true }, token);
                output.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            await ValidateExportPathAsync(root, destination, token);
            File.Move(temporary, destination, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public async Task<BackupRestorePreview> PreviewRestoreAsync(string root, string archivePath, CancellationToken token = default, IProgress<BackupProgress>? progress = null)
    {
        using var snapshot = await Task.Run(() => PrepareSnapshotAsync(archivePath, token, progress), token);
        using var lease = await LibraryWriteLock.AcquireAsync(root, token);
        EnsureReady(root);
        return await Task.Run(() => VerifySnapshotContentAsync(root, snapshot, token, progress), token);
    }

    // Returns the automatic pre-restore backup, allowing the user to reverse the restore itself.
    public async Task<string> RestoreAsync(string root, string archivePath, CancellationToken token = default, IProgress<BackupProgress>? progress = null)
    {
        using var snapshot = await Task.Run(() => PrepareSnapshotAsync(archivePath, token, progress), token);
        using var lease = await LibraryWriteLock.AcquireAsync(root, token);
        EnsureReady(root);
        // Always repeat the content check: files may have changed since the confirmation preview.
        await Task.Run(() => VerifySnapshotContentAsync(root, snapshot, token, progress), token);
        var previous = LibraryPaths.Internal(root, ".backups", "before-restore-" + Guid.NewGuid().ToString("N") + ".tagbackup");
        using var directory = LibraryPaths.HoldDirectory(root, Path.GetDirectoryName(previous)!, create: true);
        var oldSize = DatabaseSize(LibraryDbContext.CreateConnectionString(root));
        var newSize = new FileInfo(snapshot.Database).Length;
        RequireSpace((snapshot.Directory, oldSize), (root, checked(oldSize + newSize)));
        await CreateLockedAsync(root, previous, token, progress: progress);
        RequireSpace((snapshot.Directory, oldSize), (root, checked(oldSize + newSize)));
        var previousDatabase = Path.Combine(snapshot.Directory, "previous.db");
        using (var previousArchive = ZipFile.OpenRead(previous))
        {
            var previousEntry = previousArchive.GetEntry("library.db")!;
            await using var input = previousEntry.Open();
            await using var output = new FileStream(previousDatabase, FileMode.CreateNew);
            await CopyWithProgressAsync(input, output, previousEntry.Length, "准备回滚快照", token, progress);
        }
        var feedbackPath = LibraryPaths.Internal(root, "similarity-feedback.json");
        var previousFeedback = File.Exists(feedbackPath) ? await File.ReadAllBytesAsync(feedbackPath, token) : null;
        token.ThrowIfCancellationRequested();
        // From this point cancellation must not interrupt replacement or rollback.
        Report(progress, "正在提交恢复，请勿关闭应用", 0, false);
        try
        {
            await CopyDatabaseAsync(snapshot.Database, root, progress, "正在提交恢复，请勿关闭应用");
            await WriteFeedbackAsync(root, snapshot.Feedback);
        }
        catch (Exception original)
        {
            try { Report(progress, "正在回滚，请勿关闭应用", 0, false); await CopyDatabaseAsync(previousDatabase, root, progress, "正在回滚，请勿关闭应用"); await WriteFeedbackAsync(root, previousFeedback); }
            catch (Exception rollback) { throw new AggregateException($"恢复和回滚均失败；恢复前的备份位于：{previous}", original, rollback); }
            throw;
        }
        return previous;
    }

    private static Task CopyDatabaseAsync(string database, string root, IProgress<BackupProgress>? progress, string stage) => Task.Run(() =>
    {
        using var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        using var target = new SqliteConnection(LibraryDbContext.CreateConnectionString(root));
        source.Open(); target.Open(); CopySqlite(source, target, CancellationToken.None, progress, stage, false);
    });

    private static async Task WriteFeedbackAsync(string root, byte[]? bytes)
    {
        var path = LibraryPaths.Internal(root, "similarity-feedback.json");
        if (bytes == null) { if (File.Exists(path)) File.Delete(path); return; }
        if (File.Exists(path) && (await File.ReadAllBytesAsync(path)).AsSpan().SequenceEqual(bytes)) return;
        var pending = LibraryPaths.Internal(root, "similarity-feedback-" + Guid.NewGuid().ToString("N") + ".tmp");
        try { await File.WriteAllBytesAsync(pending, bytes); File.Move(pending, path, true); }
        finally { if (File.Exists(pending)) File.Delete(pending); }
    }

    private async Task CreateLockedAsync(string root, string destination, CancellationToken token, bool protectExport = false, IProgress<BackupProgress>? progress = null)
    {
        var size = DatabaseSize(LibraryDbContext.CreateConnectionString(root));
        var feedbackPath = LibraryPaths.Internal(root, "similarity-feedback.json");
        var feedbackSize = File.Exists(feedbackPath) ? new FileInfo(feedbackPath).Length : 0;
        RequireSpace((Path.GetTempPath(), size), (destination, checked(size + feedbackSize + 1024 * 1024)));
        var directory = Path.Combine(Path.GetTempPath(), "TagEverythingBackup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var snapshot = Path.Combine(directory, "library.db");
            await Task.Run(() =>
            {
                using var source = new SqliteConnection(LibraryDbContext.CreateConnectionString(root));
                using var target = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = snapshot, Pooling = false }.ToString());
                source.Open(); target.Open(); CopySqlite(source, target, token, progress, "创建数据库快照");
            }, token);
            await using (var output = new FileStream(temporary, FileMode.CreateNew))
            {
                using (var archive = new ZipArchive(output, ZipArchiveMode.Create, true))
                {
                    await using (var entry = archive.CreateEntry("library.db", CompressionLevel.Fastest).Open())
                    await using (var input = File.OpenRead(snapshot)) await CopyWithProgressAsync(input, entry, input.Length, "压缩备份", token, progress);
                    await using (var manifest = archive.CreateEntry("manifest.json").Open())
                        await JsonSerializer.SerializeAsync(manifest, new BackupManifest(1, DateTime.UtcNow, Path.GetFullPath(root), false), cancellationToken: token);
                    var feedback = LibraryPaths.Internal(root, "similarity-feedback.json");
                    if (File.Exists(feedback))
                    {
                        await using var entry = archive.CreateEntry("similarity-feedback.json").Open();
                        using var input = WindowsFiles.OpenRead(feedback); await input.CopyToAsync(entry, token);
                    }
                }
                output.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            if (protectExport) await ValidateExportPathAsync(root, destination, token);
            File.Move(temporary, destination, true);
            Report(progress, "备份完成", 100);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); Directory.Delete(directory, true); }
    }

    private static void EnsureReady(string root)
    {
        var operations = LibraryPaths.Internal(root, ".operations");
        if (Directory.Exists(operations) && Directory.EnumerateFiles(operations, "*.json").Any()) throw new IOException("请先重新打开库完成操作恢复。");
    }

    private static IDisposable HoldExportDirectory(string destination)
    {
        var volume = Path.GetPathRoot(destination)!;
        LibraryPaths.Resolve(volume, Path.GetRelativePath(volume, destination));
        return LibraryPaths.HoldDirectory(volume, Path.GetDirectoryName(destination)!);
    }

    private static Task ValidateExportPathAsync(string root, string destination, CancellationToken token) =>
        Task.Run(() => ValidateExportPathCoreAsync(root, destination, token), token);

    private static async Task ValidateExportPathCoreAsync(string root, string destination, CancellationToken token)
    {
        if (OperatingSystem.IsWindows())
        {
            using var library = WindowsFiles.OpenDirectory(root);
            using var parent = WindowsFiles.OpenDirectory(Path.GetDirectoryName(destination)!);
            root = WindowsFiles.CanonicalPath(library);
            destination = Path.Combine(WindowsFiles.CanonicalPath(parent), Path.GetFileName(destination));
        }
        var relative = Path.GetRelativePath(root, Path.GetFullPath(destination));
        if (relative.Split(Path.DirectorySeparatorChar)[0].Equals(LibraryPaths.DataDirectory, StringComparison.OrdinalIgnoreCase))
            throw new IOException("请选择库内部数据目录之外的导出位置。");
        if (Directory.Exists(destination)) throw new IOException("导出位置必须是文件。");
        await using var db = new LibraryDbContext(root);
        if (await db.Files.AnyAsync(f => EF.Functions.Collate(f.RelativePath, "NOCASE") == relative, token))
            throw new IOException("导出位置已有入库记录，请选择其他文件名或库外位置。");
        // Legacy path spelling (and Unicode case folding, which SQLite NOCASE does not support).
        var unicode = relative.Any(c => c > 127);
        var legacyPaths = await db.Files.AsNoTracking()
            .Where(f => unicode || f.RelativePath.Contains("/") || f.RelativePath.Contains("..") || f.RelativePath.Contains("~"))
            .Select(f => f.RelativePath).ToListAsync(token);
        if (legacyPaths.Any(p => Path.GetFullPath(Path.Combine(root, p)).Equals(destination, LibraryPaths.Comparison)))
            throw new IOException("导出位置已有入库记录，请选择其他文件名或库外位置。");
        if (!File.Exists(destination)) return;
        string? identity;
        uint links = 2;
        using (var file = WindowsFiles.OpenRead(destination))
        {
            identity = WindowsFiles.Identity(file.SafeFileHandle);
            if (OperatingSystem.IsWindows())
            {
                using var library = WindowsFiles.OpenDirectory(root);
                var canonicalRelative = Path.GetRelativePath(WindowsFiles.CanonicalPath(library), WindowsFiles.CanonicalPath(file.SafeFileHandle));
                if (canonicalRelative.Split(Path.DirectorySeparatorChar)[0].Equals(LibraryPaths.DataDirectory, StringComparison.OrdinalIgnoreCase) ||
                    await db.Files.AnyAsync(f => EF.Functions.Collate(f.RelativePath, "NOCASE") == canonicalRelative, token))
                    throw new IOException("导出目标指向库数据或已入库文件，请选择其他位置。");
                links = WindowsFiles.LinkCount(file.SafeFileHandle);
            }
        }
        if (identity != null && await db.Files.AnyAsync(f => f.FileIdentity == identity, token))
            throw new IOException("导出目标指向已入库文件，请选择其他位置。");
        // Only hardlinks require a fresh identity scan when old identities are absent or stale.
        var paths = links > 1 ? await db.Files.AsNoTracking().Select(f => f.RelativePath).ToListAsync(token)
            : legacyPaths.Where(p => p.Contains('~')).ToList();
        if (identity == null && links > 1 && OperatingSystem.IsWindows()) throw new IOException("无法验证导出目标的文件标识，请使用新文件名。");
        foreach (var relativePath in paths)
        {
            token.ThrowIfCancellationRequested();
            // Stored identities may be absent or stale; compare the files currently at registered paths too.
            string? currentIdentity = null;
            try
            {
                var path = LibraryPaths.Resolve(root, relativePath, contentOnly: true);
                if (!File.Exists(path)) continue;
                using var file = WindowsFiles.OpenRead(path);
                currentIdentity = WindowsFiles.Identity(file.SafeFileHandle);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (identity != null && currentIdentity == identity) throw new IOException("导出目标指向已入库文件，请选择其他位置。");
        }
    }
}
