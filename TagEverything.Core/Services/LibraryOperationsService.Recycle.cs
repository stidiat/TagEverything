using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Models;

namespace TagEverything.Core.Services;

public sealed record DeletedFileRecord(FileRecord File, List<string> Tags);
public sealed record RecycledBatch(string Id, DateTime DeletedAtUtc, int Count, string Names)
{
    public DateTime ExpiresAt => DeletedAtUtc.AddDays(30).ToLocalTime();
    public string Description => $"{DeletedAtUtc.ToLocalTime():g} · {Count} 个文件 · {Names}";
}
public sealed record RecyclePage(IReadOnlyList<RecycledBatch> Batches, int Page, int TotalPages, int TotalBatches);
public sealed record RecycledFile(string BatchId, int RecordId, string OriginalName, string RelativePath,
    long Size, DateTime DeletedAtUtc, bool IsMissing)
{
    public DateTime DeletedAt => DeletedAtUtc.ToLocalTime();
    public DateTime ExpiresAt => DeletedAtUtc.AddDays(30).ToLocalTime();
}
public sealed record RecycledFilePage(IReadOnlyList<RecycledFile> Files, int Page, int TotalPages, int TotalFiles);
public enum RecycleSortField { Name, OriginalPath, Size, DeletedAt, ExpiresAt }

public sealed partial class LibraryOperationsService
{
    public async Task<IReadOnlyList<RecycledBatch>> ListDeletedAsync(string root, CancellationToken token = default)
    {
        using var lease = await LibraryWriteLock.AcquireAsync(root, token);
        return (await ReadRecycleSummariesAsync(root, token)).Select(s => s.Batch).OrderByDescending(b => b.DeletedAtUtc).ToList();
    }

    public async Task<RecyclePage> ListDeletedPageAsync(string root, int requestedPage = 1, int pageSize = 50, CancellationToken token = default)
    {
        var batches = await ListDeletedAsync(root, token);
        pageSize = Math.Clamp(pageSize, 1, 200);
        var pages = Math.Max(1, (int)Math.Ceiling(batches.Count / (double)pageSize));
        var page = Math.Clamp(requestedPage, 1, pages);
        return new(batches.Skip((page - 1) * pageSize).Take(pageSize).ToList(), page, pages, batches.Count);
    }

    public async Task<RecycledFilePage> ListDeletedFilesPageAsync(string root, int requestedPage = 1, int pageSize = 50, CancellationToken token = default,
        RecycleSortField sortBy = RecycleSortField.DeletedAt, bool descending = true)
    {
        using var lease = await LibraryWriteLock.AcquireAsync(root, token);
        var files = (await ReadRecycleSummariesAsync(root, token, includeEntries: true))
            .SelectMany(s => s.Entries!);
        var ordered = (sortBy, descending) switch
        {
            (RecycleSortField.Name, false) => files.OrderBy(f => f.OriginalName, StringComparer.OrdinalIgnoreCase),
            (RecycleSortField.Name, true) => files.OrderByDescending(f => f.OriginalName, StringComparer.OrdinalIgnoreCase),
            (RecycleSortField.OriginalPath, false) => files.OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase),
            (RecycleSortField.OriginalPath, true) => files.OrderByDescending(f => f.RelativePath, StringComparer.OrdinalIgnoreCase),
            (RecycleSortField.Size, false) => files.OrderBy(f => f.Size),
            (RecycleSortField.Size, true) => files.OrderByDescending(f => f.Size),
            // Expiration is a fixed 30 days after deletion, so both time columns share the same order.
            (_, false) => files.OrderBy(f => f.DeletedAtUtc),
            _ => files.OrderByDescending(f => f.DeletedAtUtc)
        };
        var sorted = ordered.ThenBy(f => f.BatchId, StringComparer.Ordinal).ThenBy(f => f.RecordId).ToList();
        pageSize = Math.Clamp(pageSize, 1, 200);
        var pages = Math.Max(1, (int)Math.Ceiling(sorted.Count / (double)pageSize));
        var page = Math.Clamp(requestedPage, 1, pages);
        return new(sorted.Skip((page - 1) * pageSize).Take(pageSize).ToList(), page, pages, sorted.Count);
    }

    public Task RestoreDeletedAsync(string root, string id, CancellationToken token = default) =>
        RestoreDeletedCoreAsync(root, id, null, token);

    public Task RestoreDeletedFilesAsync(string root, string id, IReadOnlyCollection<int> recordIds, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(recordIds);
        return recordIds.Count == 0 ? Task.CompletedTask : RestoreDeletedCoreAsync(root, id, recordIds, token);
    }

    private async Task RestoreDeletedCoreAsync(string root, string id, IReadOnlyCollection<int>? recordIds, CancellationToken token)
    {
        using var lease = await LibraryWriteLock.AcquireAsync(root, token);
        EnsureNoPendingJournal(root);
        var operation = await ReadRecycledOperationAsync(root, id, token);
        if (operation.DeletedAtUtc < DateTime.UtcNow.AddDays(-30)) throw new IOException("文件已超过 30 天保留期。");
        var selectedIds = recordIds?.ToHashSet() ?? operation.Records!.Select(r => r.File.Id).ToHashSet();
        if (selectedIds.Any(id => id <= 0) || selectedIds.Count != operation.Records!.Count(r => selectedIds.Contains(r.File.Id)))
            throw new IOException("所选文件已恢复或回收记录已变化，请刷新后重试。");
        operation = operation with
        {
            Files = operation.Files.Where(f => selectedIds.Contains(f.RecordId)).ToList(),
            Records = operation.Records!.Where(r => selectedIds.Contains(r.File.Id)).ToList()
        };
        // Keep original recycle IDs in the journal even when restoring to newly allocated database IDs.
        operation = operation with { RestoredRecordIds = operation.Records.Select(r => r.File.Id).ToList() };
        await using var db = _contextFactory(root);
        var ids = operation.Records!.Select(r => r.File.Id).ToList();
        var paths = operation.Records!.Select(r => r.File.RelativePath).ToList();
        // A restored database can reuse old IDs. Allocate replacements without touching the occupying records.
        var occupied = (await db.Files.Where(f => ids.Contains(f.Id)).Select(f => f.Id).ToListAsync(token)).ToHashSet();
        if (occupied.Count > 0)
        {
            var next = Math.Max(await db.Files.MaxAsync(f => (int?)f.Id, token) ?? 0, ids.Max());
            var replacements = new Dictionary<int, int>();
            foreach (var snapshot in operation.Records!.Where(r => occupied.Contains(r.File.Id)))
            {
                var previousId = snapshot.File.Id;
                snapshot.File.Id = checked(++next);
                replacements[previousId] = snapshot.File.Id;
            }
            operation = operation with { Files = operation.Files.Select(f => replacements.TryGetValue(f.RecordId, out var id) ? f with { RecordId = id } : f).ToList() };
        }
        // Compare paths in memory with the filesystem's case rules, including non-ASCII paths.
        var registered = await db.Files.Select(f => f.RelativePath).ToListAsync(token);
        if (paths.Any(p => registered.Contains(p, StringComparer.OrdinalIgnoreCase))) throw new IOException("原路径已有入库记录，请先处理路径冲突。");
        foreach (var item in operation.Files)
        {
            var destination = LibraryPaths.Resolve(root, item.RelativePath, contentOnly: true);
            if (File.Exists(destination) || Directory.Exists(destination)) throw new IOException($"原路径已被占用，不会覆盖：{item.RelativePath}");
            using var input = WindowsFiles.OpenRead(StagedPath(root, item, "delete"));
            await VerifyRecycledFileAsync(input, item, token);
        }
        var restore = operation with { Kind = "restore" };
        var journal = WriteJournal(root, restore);
        try
        {
            foreach (var item in restore.Files)
            {
                token.ThrowIfCancellationRequested();
                var source = StagedPath(root, item, "delete");
                var destination = LibraryPaths.Resolve(root, item.RelativePath, contentOnly: true);
                using var parent = LibraryPaths.HoldDirectory(root, Path.GetDirectoryName(destination)!, create: true);
                using var trash = LibraryPaths.HoldDirectory(root, Path.GetDirectoryName(source)!);
                using var file = WindowsFiles.OpenForMove(source);
                await VerifyRecycledFileAsync(file, item, token);
                WindowsFiles.Move(file, source, destination);
                var snapshot = restore.Records!.Single(r => r.File.Id == item.RecordId).File;
                snapshot.FileIdentity = WindowsFiles.Identity(file.SafeFileHandle);
            }
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            foreach (var snapshot in restore.Records!)
            {
                snapshot.File.Tags = [];
                await new TagService().ApplyAsync(db, [snapshot.File], snapshot.Tags, [], token);
                db.Files.Add(snapshot.File);
            }
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
        }
        catch
        {
            await RecoverJournalAsync(root, journal, CancellationToken.None);
            throw;
        }
        await RecoverJournalAsync(root, journal, CancellationToken.None);
    }

    public async Task<int> EmptyRecycleBinAsync(string root, IReadOnlyCollection<string> batchIds,
        IProgress<OperationProgress>? progress = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(batchIds);
        var ids = batchIds.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        // Validate the entire confirmed selection before deleting any files.
        foreach (var id in ids) RecyclePath(root, id);
        var cleared = 0;
        for (var batchIndex = 0; batchIndex < ids.Length; batchIndex++)
        {
            token.ThrowIfCancellationRequested();
            using var lease = await LibraryWriteLock.AcquireAsync(root, token);
            EnsureNoPendingJournal(root);
            var manifest = RecyclePath(root, ids[batchIndex]);
            if (!File.Exists(manifest)) continue; // Already restored or cleaned by another operation.
            using var directory = LibraryPaths.HoldDirectory(root, Path.GetDirectoryName(manifest)!);
            var operation = await ReadRecycledOperationAsync(root, ids[batchIndex], token);
            var files = operation.Files.ToDictionary(f => f.RecordId);
            var removed = new HashSet<int>();
            try
            {
                foreach (var record in operation.Records!)
                {
                    token.ThrowIfCancellationRequested();
                    if (files.TryGetValue(record.File.Id, out var item))
                    {
                        var path = StagedPath(root, item, "delete");
                        if (File.Exists(path))
                        {
                            using var parent = LibraryPaths.HoldDirectory(root, Path.GetDirectoryName(path)!);
                            using var file = WindowsFiles.OpenForMove(path);
                            await VerifyRecycledFileAsync(file, item, token);
                            token.ThrowIfCancellationRequested();
                            WindowsFiles.Delete(file, path);
                        }
                    }
                    removed.Add(record.File.Id);
                    cleared++;
                    progress?.Report(new($"正在清空回收站：已清除 {cleared} 个文件。",
                        (batchIndex + removed.Count / (double)operation.Records.Count) * 100 / ids.Length));
                }
            }
            finally
            {
                // Persist completed deletions even when cancellation or a file error interrupts a batch.
                // Files added to the recycle bin after confirmation are outside this batch snapshot.
                if (removed.Count == operation.Records!.Count)
                {
                    File.Delete(manifest);
                    DeleteRecycleSummary(root, operation.RecycleId!);
                }
                else if (removed.Count > 0)
                {
                    WriteRecycleManifest(root, operation with
                    {
                        Records = operation.Records.Where(r => !removed.Contains(r.File.Id)).ToList(),
                        Files = operation.Files.Where(f => !removed.Contains(f.RecordId)).ToList()
                    });
                }
            }
        }
        return cleared;
    }

    public async Task PurgeDeletedAsync(string root, CancellationToken token = default)
    {
        while (await PurgeDeletedBatchAsync(root, 4, token) > 0) await Task.Yield();
    }

    public async Task<int> PurgeDeletedBatchAsync(string root, int maxFiles = 4, CancellationToken token = default)
    {
        using var lease = await LibraryWriteLock.AcquireAsync(root, token);
        EnsureNoPendingJournal(root);
        var work = 0;
        foreach (var summary in (await ReadRecycleSummariesAsync(root, token)).Where(o => o.Batch.DeletedAtUtc < DateTime.UtcNow.AddDays(-30)))
        {
            var operation = await ReadRecycledOperationAsync(root, summary.Batch.Id, token);
            if (operation.DeletedAtUtc >= DateTime.UtcNow.AddDays(-30)) continue;
            foreach (var item in operation.Files)
            {
                token.ThrowIfCancellationRequested();
                var path = StagedPath(root, item, "delete");
                if (!File.Exists(path)) continue;
                using var parent = LibraryPaths.HoldDirectory(root, Path.GetDirectoryName(path)!);
                using var file = WindowsFiles.OpenForMove(path);
                await VerifyRecycledFileAsync(file, item, token);
                WindowsFiles.Delete(file, path);
                if (++work >= Math.Max(1, maxFiles)) return work;
            }
            File.Delete(RecyclePath(root, operation.RecycleId!));
            DeleteRecycleSummary(root, operation.RecycleId!);
            if (++work >= Math.Max(1, maxFiles)) return work;
        }
        return work;
    }

    private static async Task CompleteRestoreAsync(string root, LibraryOperation operation, CancellationToken token)
    {
        var path = RecyclePath(root, operation.RecycleId!);
        // Old restore journals represent an entire batch.
        if (operation.RestoredRecordIds == null || !File.Exists(path))
        {
            File.Delete(path);
            DeleteRecycleSummary(root, operation.RecycleId!);
            return;
        }
        var original = await ReadRecycledOperationAsync(root, operation.RecycleId!, token);
        var restoredIds = operation.RestoredRecordIds.ToHashSet();
        for (var i = 0; i < operation.RestoredRecordIds.Count; i++)
        {
            var previous = original.Records!.SingleOrDefault(r => r.File.Id == operation.RestoredRecordIds[i]);
            var restored = operation.Records![i].File;
            if (previous != null && (previous.File.Hash != restored.Hash || previous.File.RelativePath != restored.RelativePath))
                throw new IOException("回收记录已变化，已保留操作日志供重试。");
        }
        var remaining = original.Records!.Where(r => !restoredIds.Contains(r.File.Id)).ToList();
        if (remaining.Count == 0)
        {
            File.Delete(path);
            DeleteRecycleSummary(root, operation.RecycleId!);
        }
        else if (remaining.Count != original.Records!.Count)
        {
            WriteRecycleManifest(root, original with
            {
                Records = remaining,
                Files = original.Files.Where(f => !restoredIds.Contains(f.RecordId)).ToList()
            });
        }
    }

    private async Task RecoverRestoreAsync(string root, LibraryOperation operation, CancellationToken token)
    {
        ValidateRecycleOperation(root, operation);
        await using var db = _contextFactory(root);
        var ids = operation.Records!.Select(r => r.File.Id).ToList();
        var current = await db.Files.Where(f => ids.Contains(f.Id)).Select(f => new { f.Id, f.Hash, f.RelativePath }).ToListAsync(token);
        if (current.Count == operation.Records!.Count && operation.Records.All(s =>
            current.Any(f => f.Id == s.File.Id && f.Hash == s.File.Hash && f.RelativePath == s.File.RelativePath)))
        {
            await CompleteRestoreAsync(root, operation, token);
            return;
        }
        if (current.Count != 0) throw new IOException("恢复记录状态不一致，请检查操作日志。");
        foreach (var item in operation.Files)
        {
            var source = LibraryPaths.Resolve(root, item.RelativePath, contentOnly: true);
            var staged = StagedPath(root, item, "delete");
            if (!File.Exists(source)) continue;
            if (File.Exists(staged)) throw new IOException("恢复源和暂存文件同时存在，已保留两份文件。");
            using var parent = LibraryPaths.HoldDirectory(root, Path.GetDirectoryName(source)!);
            using var trash = LibraryPaths.HoldDirectory(root, Path.GetDirectoryName(staged)!, create: true);
            using var file = WindowsFiles.OpenForMove(source);
            await VerifyRecycledFileAsync(file, item, token);
            WindowsFiles.Move(file, source, staged);
        }
    }

    private static async Task VerifyRecycledFileAsync(FileStream file, OperationFile item, CancellationToken token)
    {
        if ((item.FileIdentity != null && WindowsFiles.Identity(file.SafeFileHandle) != item.FileIdentity) ||
            await HashService.CalculateSha256Async(file, token) != item.Hash)
            throw new IOException($"回收文件已被替换或修改，已保留：{item.RelativePath}");
    }

    private static string RecyclePath(string root, string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new IOException("回收记录编号无效。");
        return LibraryPaths.Internal(root, ".recycle", id + ".json");
    }

    private static void ValidateRecycleOperation(string root, LibraryOperation operation)
    {
        if (operation.Records is not { Count: > 0 } || operation.DeletedAtUtc == null || operation.RecycleId == null)
            throw new IOException("回收记录不完整。");
        RecyclePath(root, operation.RecycleId);
        if (operation.Records.Any(r => r.File.Id <= 0) || operation.Records.Select(r => r.File.Id).Distinct().Count() != operation.Records.Count)
            throw new IOException("回收记录包含重复或无效编号。");
        if (operation.RestoredRecordIds is { } restored && (restored.Count != operation.Records.Count ||
            restored.Any(id => id <= 0) || restored.Distinct().Count() != restored.Count))
            throw new IOException("恢复文件清单无效。");
        foreach (var record in operation.Records) LibraryPaths.Resolve(root, record.File.RelativePath, contentOnly: true);
        foreach (var item in operation.Files)
        {
            StagedPath(root, item, "delete");
            if (!operation.Records.Any(r => r.File.Id == item.RecordId && r.File.Hash == item.Hash && r.File.RelativePath == item.RelativePath))
                throw new IOException("回收文件与记录不匹配。");
        }
        if (operation.Files.Select(f => f.RecordId).Distinct().Count() != operation.Files.Count ||
            operation.Files.Select(f => f.StagedName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != operation.Files.Count ||
            operation.Records.Any(r => !r.File.IsMissing && !operation.Files.Any(f => f.RecordId == r.File.Id)))
            throw new IOException("回收文件清单不完整。");
    }

    private static void WriteRecycleManifest(string root, LibraryOperation operation)
    {
        ValidateRecycleOperation(root, operation);
        var path = RecyclePath(root, operation.RecycleId!);
        using var directory = LibraryPaths.HoldDirectory(root, Path.GetDirectoryName(path)!, create: true);
        var temporary = LibraryPaths.Internal(root, ".recycle", operation.RecycleId + ".tmp");
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        { JsonSerializer.Serialize(stream, operation); stream.Flush(true); }
        File.Move(temporary, path, true);
        TryWriteRecycleSummary(root, path, new(operation.RecycleId!, operation.DeletedAtUtc!.Value, operation.Records!.Count,
            string.Join("、", operation.Records.Take(3).Select(r => r.File.OriginalName))), operation.Files,
            operation.Records.Select(r => new RecycledFile(operation.RecycleId!, r.File.Id, r.File.OriginalName,
                r.File.RelativePath, r.File.Size, operation.DeletedAtUtc.Value, r.File.IsMissing)).ToList());
    }

    private static async Task<LibraryOperation> ReadRecycledOperationAsync(string root, string id, CancellationToken token)
    {
        using var stream = WindowsFiles.OpenRead(RecyclePath(root, id));
        var operation = await JsonSerializer.DeserializeAsync<LibraryOperation>(stream, cancellationToken: token)
            ?? throw new IOException("回收记录为空。");
        ValidateRecycleOperation(root, operation);
        if (operation.Kind != "delete" || operation.RecycleId != id) throw new IOException("回收记录类型或编号无效。");
        return operation;
    }

    private sealed record RecycleSummary(long Length, long ModifiedTicks, RecycledBatch Batch, List<OperationFile> Files, List<RecycledFile>? Entries = null);
    private sealed record RecycleSummaryHeader(long Length, long ModifiedTicks, RecycledBatch Batch);
    // These DTOs deliberately omit thumbnails and other large snapshot fields when upgrading old manifests.
    private sealed record RecordName(int Id, string OriginalName, string RelativePath, long Size, bool IsMissing);
    private sealed record RecordSummary(RecordName File);
    private sealed record ManifestSummary(string Kind, string RecycleId, DateTime DeletedAtUtc, List<RecordSummary> Records, List<OperationFile> Files);

    private static void DeleteRecycleSummary(string root, string id)
    {
        try { var path = LibraryPaths.Internal(root, ".recycle", id + ".summary"); if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { System.Diagnostics.Trace.TraceWarning("无法清理回收站摘要缓存：" + ex.Message); }
    }

    private static void TryWriteRecycleSummary(string root, string path, RecycledBatch batch, List<OperationFile> files, List<RecycledFile> entries)
    {
        try { WriteRecycleSummary(root, path, batch, files, entries); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { System.Diagnostics.Trace.TraceWarning("无法写入回收站摘要缓存：" + ex.Message); }
    }

    private static void WriteRecycleSummary(string root, string path, RecycledBatch batch, List<OperationFile> files, List<RecycledFile> entries)
    {
        using var directory = LibraryPaths.HoldDirectory(root, Path.GetDirectoryName(path)!, create: true);
        var info = new FileInfo(path);
        var summary = LibraryPaths.Internal(root, ".recycle", batch.Id + ".summary");
        var temporary = LibraryPaths.Internal(root, ".recycle", batch.Id + ".summary.tmp");
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        { JsonSerializer.Serialize(stream, new RecycleSummary(info.Length, info.LastWriteTimeUtc.Ticks, batch, files, entries)); stream.Flush(true); }
        File.Move(temporary, summary, true);
    }

    private static async Task<List<RecycleSummary>> ReadRecycleSummariesAsync(string root, CancellationToken token, bool includeFiles = false, bool includeEntries = false)
    {
        var directory = LibraryPaths.Internal(root, ".recycle");
        var result = new List<RecycleSummary>();
        if (Directory.Exists(directory))
            foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
            {
                token.ThrowIfCancellationRequested();
                var id = Path.GetFileNameWithoutExtension(path);
                RecyclePath(root, id);
                var info = new FileInfo(path);
                RecycleSummary? summary = null;
                try
                {
                    var summaryPath = LibraryPaths.Internal(root, ".recycle", id + ".summary");
                    if (File.Exists(summaryPath))
                    {
                        using var input = WindowsFiles.OpenRead(summaryPath);
                        if (includeFiles || includeEntries) summary = await JsonSerializer.DeserializeAsync<RecycleSummary>(input, cancellationToken: token);
                        else
                        {
                            var header = await JsonSerializer.DeserializeAsync<RecycleSummaryHeader>(input, cancellationToken: token);
                            if (header != null) summary = new(header.Length, header.ModifiedTicks, header.Batch, []);
                        }
                    }
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }
                if (summary?.Batch == null || summary.Files == null || summary.Length != info.Length || summary.ModifiedTicks != info.LastWriteTimeUtc.Ticks || summary.Batch.Id != id ||
                    (includeEntries && (summary.Entries == null || summary.Entries.Count != summary.Batch.Count ||
                        summary.Entries.Any(e => e == null || e.BatchId != id || e.RecordId <= 0) || summary.Entries.Select(e => e.RecordId).Distinct().Count() != summary.Entries.Count)))
                {
                    using var input = WindowsFiles.OpenRead(path);
                    var manifest = await JsonSerializer.DeserializeAsync<ManifestSummary>(input, cancellationToken: token) ?? throw new IOException("回收记录为空。");
                    if (manifest.Kind != "delete" || manifest.RecycleId != id || manifest.Records is not { Count: > 0 } || manifest.Files == null)
                        throw new IOException("回收记录不完整。");
                    var batch = new RecycledBatch(id, manifest.DeletedAtUtc, manifest.Records.Count, string.Join("、", manifest.Records.Take(3).Select(r => r.File.OriginalName)));
                    var entries = manifest.Records.Select(r => new RecycledFile(id, r.File.Id, r.File.OriginalName,
                        r.File.RelativePath, r.File.Size, manifest.DeletedAtUtc, r.File.IsMissing)).ToList();
                    if (entries.Any(e => e.RecordId <= 0) || entries.Select(e => e.RecordId).Distinct().Count() != entries.Count)
                        throw new IOException("回收记录包含重复或无效编号。");
                    TryWriteRecycleSummary(root, path, batch, manifest.Files, entries);
                    summary = new(info.Length, info.LastWriteTimeUtc.Ticks, batch, manifest.Files, entries);
                }
                result.Add(summary);
            }
        return result;
    }
}
