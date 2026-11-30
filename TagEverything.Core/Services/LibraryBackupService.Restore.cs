using System.IO.Compression;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Data;

namespace TagEverything.Core.Services;

public sealed partial class LibraryBackupService
{
    private sealed class PreparedBackup(string directory, string database, BackupManifest manifest, byte[]? feedback) : IDisposable
    {
        public string Directory { get; } = directory;
        public string Database { get; } = database;
        public BackupManifest Manifest { get; } = manifest;
        public byte[]? Feedback { get; } = feedback;
        public void Dispose() => System.IO.Directory.Delete(Directory, true);
    }

    private async Task<PreparedBackup> PrepareSnapshotAsync(string archivePath, CancellationToken token, IProgress<BackupProgress>? progress)
    {
        var directory = Path.Combine(Path.GetTempPath(), "TagEverythingRestore-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(directory);
        try
        {
            var database = Path.Combine(directory, "library.db");
            byte[]? feedback = null;
            BackupManifest manifest;
            using (var archive = ZipFile.OpenRead(archivePath))
            {
                var manifestEntry = archive.GetEntry("manifest.json") ?? throw new IOException("备份缺少说明文件。");
                if (manifestEntry.Length > 32768) throw new IOException("备份说明文件过大。");
                await using var manifestStream = manifestEntry.Open();
                using var manifestBytes = new MemoryStream();
                await CopyWithProgressAsync(manifestStream, manifestBytes, manifestEntry.Length, "读取备份说明", token, progress);
                manifest = JsonSerializer.Deserialize<BackupManifest>(manifestBytes.ToArray())
                    ?? throw new IOException("备份说明文件为空。");
                if (manifest.FormatVersion != 1) throw new IOException("不支持的备份格式。");
                var entry = archive.GetEntry("library.db") ?? throw new IOException("备份缺少数据库。");
                if (entry.Length <= 0 || entry.Length > long.MaxValue / 3) throw new IOException("备份数据库大小无效。");
                RequireSpace((directory, checked(entry.Length * 2 + 16 * 1024 * 1024)));
                await using (var input = entry.Open())
                await using (var output = new FileStream(database, FileMode.CreateNew))
                    await CopyWithProgressAsync(input, output, entry.Length, "解压备份数据库", token, progress);
                var feedbackEntry = archive.GetEntry("similarity-feedback.json");
                if (feedbackEntry != null)
                {
                    if (feedbackEntry.Length > 16 * 1024 * 1024) throw new IOException("相似反馈数据过大。");
                    await using var input = feedbackEntry.Open();
                    using var output = new MemoryStream(); await CopyWithProgressAsync(input, output, feedbackEntry.Length, "读取相似反馈", token, progress);
                    feedback = output.ToArray();
                    _ = JsonSerializer.Deserialize<HashSet<string>>(feedback) ?? throw new IOException("相似反馈数据无效。");
                }
            }
            await using (var check = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            {
                await check.OpenAsync(token);
                using var interruption = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(check.Handle));
                Report(progress, "检查备份完整性", 0);
                using var integrity = check.CreateCommand(); integrity.CommandText = "PRAGMA quick_check";
                if (!Equals(await integrity.ExecuteScalarAsync(token), "ok")) throw new IOException("备份数据库完整性检查失败。");
                await using var db = new LibraryDbContext(new DbContextOptionsBuilder<LibraryDbContext>().UseSqlite(check).Options);
                var known = db.Database.GetMigrations().ToHashSet();
                var applied = (await db.Database.GetAppliedMigrationsAsync(token)).ToList();
                if (applied.Count == 0 || applied.Any(m => !known.Contains(m))) throw new IOException("备份数据库版本不兼容。");
                using var tables = check.CreateCommand();
                tables.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN ('Files','Tags','FileTags')";
                if (Convert.ToInt32(await tables.ExecuteScalarAsync(token)) != 3) throw new IOException("备份缺少文件或标签表。");
            }
            // Migrations and validation affect only the temporary snapshot.
            await using (var upgraded = OpenSnapshot(database))
            {
                token.ThrowIfCancellationRequested();
                Report(progress, "升级并检查备份结构", 0);
                await upgraded.Database.MigrateAsync(token);
                await upgraded.Database.ExecuteSqlRawAsync("UPDATE LibraryState SET CacheEpoch = lower(hex(randomblob(16))) WHERE Id = 1", token);
                _ = await upgraded.Files.AsNoTracking().Include(f => f.Tags).Take(1).ToListAsync(token);
                await upgraded.Database.OpenConnectionAsync(token);
                using var command = upgraded.Database.GetDbConnection().CreateCommand(); command.CommandText = "PRAGMA foreign_key_check";
                await using var reader = await command.ExecuteReaderAsync(token);
                if (await reader.ReadAsync(token)) throw new IOException("备份中的文件与标签关联不完整。");
            }
            token.ThrowIfCancellationRequested();
            return new(directory, database, manifest, feedback);
        }
        catch (Exception ex)
        {
            System.IO.Directory.Delete(directory, true);
            if (token.IsCancellationRequested) throw new OperationCanceledException("备份准备已取消。", ex, token);
            throw;
        }
    }

    private static LibraryDbContext OpenSnapshot(string database) => new(new DbContextOptionsBuilder<LibraryDbContext>().UseSqlite(
        new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()).Options);

    private static async Task<BackupRestorePreview> VerifySnapshotContentAsync(string root, PreparedBackup snapshot, CancellationToken token, IProgress<BackupProgress>? progress)
    {
        await using var db = OpenSnapshot(snapshot.Database);
        // Availability/identity in a backup must never be trusted for the destination library.
        await db.Files.ExecuteUpdateAsync(s => s.SetProperty(f => f.IsMissing, true).SetProperty(f => f.FileIdentity, (string?)null), token);
        var records = await db.Files.AsNoTracking().Select(f => new { f.Id, f.RelativePath, f.Hash }).ToListAsync(token);
        var matching = 0;
        var different = 0;
        var missing = 0;
        var unavailable = 0;
        var completed = 0;
        var byteProgressReported = false;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Report(progress, "核验文件内容", 0);
        foreach (var record in records)
        {
            token.ThrowIfCancellationRequested();
            if (completed == 0 || clock.ElapsedMilliseconds >= 100)
            {
                Report(progress, "核验文件内容", completed * 100d / Math.Max(1, records.Count), detail: $"{completed + 1} / {records.Count} · {record.RelativePath}");
                clock.Restart();
            }
            try
            {
                var path = LibraryPaths.Resolve(root, record.RelativePath, contentOnly: true);
                if (!File.Exists(path)) { missing++; continue; }
                using var directory = LibraryPaths.HoldDirectory(root, Path.GetDirectoryName(path)!);
                using var file = WindowsFiles.OpenRead(path);
                var hash = await HashWithProgressAsync(file, token, bytes =>
                {
                    if (!byteProgressReported || clock.ElapsedMilliseconds >= 100)
                    {
                        Report(progress, "核验文件内容", (completed + bytes / (double)Math.Max(1, file.Length)) * 100 / Math.Max(1, records.Count),
                            detail: $"{completed + 1} / {records.Count} · {record.RelativePath} · {bytes:N0} / {file.Length:N0} 字节");
                        byteProgressReported = true; clock.Restart();
                    }
                });
                if (hash != record.Hash) { different++; continue; }
                var identity = WindowsFiles.Identity(file.SafeFileHandle);
                var size = file.Length;
                var created = File.GetCreationTimeUtc(file.SafeFileHandle);
                var modified = File.GetLastWriteTimeUtc(file.SafeFileHandle);
                await db.Files.Where(f => f.Id == record.Id).ExecuteUpdateAsync(s => s.SetProperty(f => f.IsMissing, false)
                    .SetProperty(f => f.FileIdentity, identity).SetProperty(f => f.Size, size)
                    .SetProperty(f => f.FileCreationTime, created).SetProperty(f => f.FileModificationTime, modified), token);
                matching++;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            { throw new IOException($"备份中的文件路径无效：{record.RelativePath}", ex); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { unavailable++; }
            finally { completed++; }
        }
        Report(progress, "文件核验完成", 100);
        token.ThrowIfCancellationRequested();
        return new(snapshot.Manifest, records.Count, matching, different, missing, unavailable);
    }
}
