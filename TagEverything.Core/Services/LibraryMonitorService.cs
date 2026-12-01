using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Data;
using TagEverything.Core.Models;
using Newtonsoft.Json.Linq;

namespace TagEverything.Core.Services;

public sealed class LibraryMonitorErrorEventArgs(string operation, Exception exception) : EventArgs
{
    public string Operation { get; } = operation;
    public Exception Exception { get; } = exception;
}
public sealed record LibraryScanProgress(string Stage, int Completed, int Total, string? FileName = null)
{
    public double Percent => Total == 0 ? 0 : Completed * 100d / Total;
}

public sealed class LibraryMonitorService : IDisposable
{
    private sealed record Change(string Root, string? OldPath = null, string? NewPath = null, bool Full = false, bool RetryPreviews = false);
    private string _root;
    private readonly FileSystemWatcher _watcher;
    private readonly Channel<Change> _changes = Channel.CreateBounded<Change>(new BoundedChannelOptions(2048) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private readonly ImportAnalysisService _analysis;
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private bool _disposed;
    private int _fullRescan;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _retries = new(StringComparer.OrdinalIgnoreCase);
    public event EventHandler? LibraryChanged;
    public event EventHandler<LibraryMonitorErrorEventArgs>? MonitoringError;
    public IReadOnlyList<string> UntrackedFiles { get; private set; } = Array.Empty<string>();

    public LibraryMonitorService(string libraryPath) : this(libraryPath, new(new HashService(), new MetadataExtractionService())) { }
    public LibraryMonitorService(string libraryPath, ImportAnalysisService analysis)
    {
        _root = Path.GetFullPath(libraryPath);
        _analysis = analysis;
        Directory.CreateDirectory(_root);
        _watcher = new(_root) { IncludeSubdirectories = true, Filter = "*", NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size };
        _watcher.Created += (_, e) => Enqueue(e.FullPath);
        _watcher.Deleted += (_, e) => Enqueue(e.FullPath);
        _watcher.Changed += (_, e) => Enqueue(e.FullPath);
        _watcher.Renamed += (_, e) => { if (!Internal(e.OldFullPath) && !Internal(e.FullPath)) Write(new(_root, e.OldFullPath, e.FullPath)); };
        _watcher.Error += (_, _) => Write(new(_root, Full: true));
        _watcher.EnableRaisingEvents = true;
        _worker = Task.Run(ProcessAsync);
        Write(new(_root));
    }

    public void UpdatePath(string newPath)
    {
        var root = Path.GetFullPath(newPath);
        Directory.CreateDirectory(root);
        _watcher.EnableRaisingEvents = false;
        _watcher.Path = root;
        _root = root;
        UntrackedFiles = Array.Empty<string>();
        _watcher.EnableRaisingEvents = true;
        Write(new(root));
    }

    private bool Internal(string path) => Path.GetRelativePath(_root, path).Split(Path.DirectorySeparatorChar)[0].Equals("TagEverythingData", StringComparison.OrdinalIgnoreCase);
    private void Write(Change change)
    {
        if (!_disposed && !_changes.Writer.TryWrite(change)) Interlocked.Exchange(ref _fullRescan, 1);
    }
    private void Enqueue(string path)
    {
        if (!Internal(path)) { _retries.TryRemove(path, out _); Write(new(_root, NewPath: path)); }
    }

    private async Task ProcessAsync()
    {
        try
        {
            while (await _changes.Reader.WaitToReadAsync(_stop.Token))
            {
                await Task.Delay(350, _stop.Token);
                var batch = new List<Change>();
                while (_changes.Reader.TryRead(out var item)) if (item.Root == _root) batch.Add(item);
                if (Interlocked.Exchange(ref _fullRescan, 0) != 0) batch.Add(new(_root, Full: true));
                if (batch.Count == 0) continue;
                var root = _root;
                try
                {
                    await ReconcileAsync(root, batch, _stop.Token);
                    if (!_disposed && root == _root) LibraryChanged?.Invoke(this, EventArgs.Empty);
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
                catch (Exception ex) { if (!_disposed && root == _root) MonitoringError?.Invoke(this, new("文件同步", ex)); }
            }
        }
        catch (OperationCanceledException) { }
    }

    public Task ReconcileAsync(CancellationToken token = default) => ReconcileAsync(true, null, token);
    public Task ReconcileAsync(bool deep, IProgress<LibraryScanProgress>? progress, CancellationToken token = default)
    {
        var root = _root;
        return Task.Run(() => ReconcileAsync(root, [new(root, Full: deep)], token, progress), token);
    }
    public void RequestRefresh() => Write(new(_root));

    public Task RetryFailedPreviewsAsync(IProgress<LibraryScanProgress>? progress = null, CancellationToken token = default)
    {
        var root = _root;
        return Task.Run(() => ReconcileAsync(root, [new(root, RetryPreviews: true)], token, progress), token);
    }

    private async Task ReconcileAsync(string root, List<Change> batch, CancellationToken token, IProgress<LibraryScanProgress>? progress = null)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        await _scanGate.WaitAsync(cancellation.Token);
        try { await ReconcileCoreAsync(root, batch, cancellation.Token, progress); }
        catch (OperationCanceledException) when (root != _root || _disposed) { }
        finally { _scanGate.Release(); }
    }

    private async Task ReconcileCoreAsync(string root, List<Change> batch, CancellationToken token, IProgress<LibraryScanProgress>? progress)
    {
        progress?.Report(new("等待库写入完成", 0, 0));
        using var lease = new LibraryScanLease(root, () => root == _root && !_disposed, token);
        await lease.AcquireAsync();
        progress?.Report(new("读取目录与文件记录", 0, 0));
        if (root != _root || _disposed) return;
        await using var db = new LibraryDbContext(root);
        var retryPreviews = batch.All(c => c.RetryPreviews);
        var scopes = CollapseScopes(batch.SelectMany(c => new[] { c.OldPath, c.NewPath })
            .OfType<string>().Select(p => Path.GetFullPath(p)));
        var scanAll = batch.Any(c => c.Full || (c.OldPath == null && c.NewPath == null)) ||
            scopes.Any(p => Path.TrimEndingDirectorySeparator(p).Equals(Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase));
        // Directory renames must update descendants before checking which paths disappeared.
        foreach (var change in batch.Where(c => c.OldPath != null && c.NewPath != null))
        {
            var oldRelative = Path.GetRelativePath(root, change.OldPath!);
            var newRelative = Path.GetRelativePath(root, change.NewPath!);
            var prefix = oldRelative + Path.DirectorySeparatorChar;
            var name = Path.GetFileName(newRelative);
            var extension = FileRecord.GetFileExtension(name);
            // A preceding batch may have observed the disappearance before this rename arrived.
            // Recover those missing rows only after verifying content at the destination.
            var renamedRecords = await Inventory(db).Where(f =>
                (EF.Functions.Collate(f.RelativePath, "NOCASE") == oldRelative || f.RelativePath.StartsWith(prefix)))
                .ToListAsync(token);
            foreach (var record in renamedRecords)
            {
                try
                {
                    var relative = newRelative + record.RelativePath[oldRelative.Length..];
                    var path = LibraryPaths.Resolve(root, relative, contentOnly: true);
                    using var file = WindowsFiles.OpenRead(path);
                    if (record.IsMissing && await lease.ReadAsync(() => HashService.CalculateSha256Async(file, token)) != record.Hash) continue;
                    await Unchanged(db, record).ExecuteUpdateAsync(s => s
                        .SetProperty(f => f.SavedName, record.RelativePath.Equals(oldRelative, StringComparison.OrdinalIgnoreCase) ? name : Path.GetFileName(relative))
                        .SetProperty(f => f.OriginalName, f => EF.Functions.Collate(f.RelativePath, "NOCASE") == oldRelative ? name : f.OriginalName)
                        .SetProperty(f => f.FileExtension, f => EF.Functions.Collate(f.RelativePath, "NOCASE") == oldRelative ? extension : f.FileExtension)
                        .SetProperty(f => f.RelativePath, relative), token);
                }
                catch (IOException ex) when (lease.IsHeld)
                {
                    var attempts = _retries.AddOrUpdate(change.NewPath!, 1, (_, value) => value + 1);
                    if (attempts <= 3) Write(change);
                    else if (attempts == 4) MonitoringError?.Invoke(this, new("重命名文件暂时无法核验", ex));
                }
            }
        }
        db.ChangeTracker.Clear();
        // Exclude BLOBs from the inventory query.
        var inventoryQuery = Inventory(db);
        var inventory = new List<FileRecord>();
        if (scanAll) inventory = await inventoryQuery.ToListAsync(token);
        else
        {
            foreach (var scope in scopes)
            {
                var relative = Path.GetRelativePath(root, scope);
                var prefix = relative + Path.DirectorySeparatorChar;
                inventory.AddRange(await inventoryQuery.Where(f =>
                    EF.Functions.Collate(f.RelativePath, "NOCASE") == relative || f.RelativePath.StartsWith(prefix)).ToListAsync(token));
            }
            inventory = inventory.DistinctBy(f => f.Id).ToList();
        }
        if (retryPreviews) inventory = inventory.Where(f => HasRetryablePreviewFailure(f.MetadataJson)).ToList();
        var filesOnDisk = retryPreviews ? [] : await lease.ReadAsync(() => Task.FromResult(
            (scanAll ? EnumerateExternalFiles(root, token: token) : EnumerateAffectedFiles(root, scopes, token))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList()));
        var managedPaths = inventory.Select(f => Path.GetFullPath(Path.Combine(root, f.RelativePath))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var availablePaths = await lease.ReadAsync(() => Task.FromResult(
            inventory.ToDictionary(f => f.Id, f => FindContentPath(root, f.RelativePath))));
        var missing = inventory.Where(f => availablePaths[f.Id] == null).ToList();
        if (!retryPreviews && scanAll && missing.Count > 0)
        {
            // Recover offline/missed renames only for an unambiguous content hash match.
            var missingByHash = missing.GroupBy(f => f.Hash).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single());
            var missingSizes = missingByHash.Values.Select(f => f.Size).ToHashSet();
            var candidates = new Dictionary<string, List<string>>();
            await lease.ReadAsync(async () =>
            {
                foreach (var path in filesOnDisk.Where(p => !managedPaths.Contains(p)))
                {
                    try
                    {
                        if (!missingSizes.Contains(new FileInfo(path).Length)) continue;
                        var safePath = LibraryPaths.Resolve(root, Path.GetRelativePath(root, path), contentOnly: true);
                        using var file = WindowsFiles.OpenRead(safePath);
                        var hash = await HashService.CalculateSha256Async(file, token);
                        if (missingByHash.ContainsKey(hash)) { if (!candidates.TryGetValue(hash, out var list)) candidates[hash] = list = []; list.Add(path); }
                    }
                    catch (IOException) { }
                }
                return true;
            });
            foreach (var pair in candidates.Where(p => p.Value.Count == 1))
            {
                var record = missingByHash[pair.Key];
                var relative = Path.GetRelativePath(root, pair.Value[0]);
                var extension = FileRecord.GetFileExtension(Path.GetFileName(relative));
                var candidatePath = FindContentPath(root, relative);
                if (candidatePath == null) continue;
                using var file = WindowsFiles.OpenRead(candidatePath);
                if (await lease.ReadAsync(() => HashService.CalculateSha256Async(file, token)) != record.Hash ||
                    FindContentPath(root, record.RelativePath) != null ||
                    await db.Files.AnyAsync(f => EF.Functions.Collate(f.RelativePath, "NOCASE") == relative, token)) continue;
                var updated = await Unchanged(db, record).ExecuteUpdateAsync(s => s.SetProperty(f => f.RelativePath, relative)
                    .SetProperty(f => f.SavedName, Path.GetFileName(relative)).SetProperty(f => f.OriginalName, Path.GetFileName(relative))
                    .SetProperty(f => f.FileExtension, extension)
                    .SetProperty(f => f.IsMissing, true), token);
                if (updated == 0) continue;
                availablePaths[record.Id] = candidatePath;
                record.RelativePath = relative;
                record.IsMissing = true;
            }
        }
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var touched = batch.Where(c => c.NewPath != null).Select(c => c.NewPath!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var full = batch.Any(c => c.Full);
        var completed = 0;
        foreach (var record in inventory)
        {
            token.ThrowIfCancellationRequested();
            // Even an unchanged large inventory yields between small batches of filesystem checks.
            if (completed > 0 && completed % 32 == 0)
                await lease.ReadAsync(async () => { await Task.Yield(); return true; });
            progress?.Report(new(retryPreviews ? "修复预览" : full ? "全量生成" : "检查文件变化", completed++, inventory.Count, record.RelativePath));
            if (root != _root || _disposed) return;
            var path = availablePaths[record.Id];
            if (path == null)
            {
                path = FindContentPath(root, record.RelativePath);
                if (path == null)
                {
                    if (!record.IsMissing)
                        await Unchanged(db, record).ExecuteUpdateAsync(s => s.SetProperty(f => f.IsMissing, true), token);
                    continue;
                }
            }
            paths.Add(path);
            try
            {
                string? identity;
                long size;
                DateTime modified;
                using (var file = WindowsFiles.OpenRead(path))
                {
                    identity = WindowsFiles.Identity(file.SafeFileHandle);
                    size = file.Length;
                    modified = File.GetLastWriteTimeUtc(file.SafeFileHandle);
                }
                if (record.IsMissing || full || retryPreviews || NeedsVisualUpgrade(record) || touched.Contains(path) || size != record.Size ||
                    modified != record.FileModificationTime ||
                    (record.FileIdentity != null && record.FileIdentity != identity))
                {
                    // Do not hold a file handle throughout decoding: deletion of this very
                    // record must also be able to proceed while the write lock is yielded.
                    var result = await lease.ReadAsync(() => _analysis.AnalyzeAsync(path, token: token));
                    if (record.IsMissing && result.FileHash != record.Hash) continue;
                    // Re-resolve ancestors after yielding. A renamed/replaced parent must not
                    // receive results calculated from the former file at this pathname.
                    var currentPath = LibraryPaths.Resolve(root, record.RelativePath, contentOnly: true);
                    using var currentFile = WindowsFiles.OpenRead(currentPath);
                    if (currentFile.Length != result.Size || File.GetLastWriteTimeUtc(currentFile.SafeFileHandle) != result.LastWriteTime ||
                        WindowsFiles.Identity(currentFile.SafeFileHandle) != identity) { Write(new(root)); continue; }
                    // Compare BLOBs in SQLite so identical regeneration does not rewrite
                    // previews into the WAL or load them into the inventory snapshot.
                    await Unchanged(db, record).Where(f =>
                        f.Size != result.Size || f.Hash != result.FileHash || f.IsMissing || f.FileIdentity != identity ||
                        f.FileCreationTime != result.CreationTime.ToUniversalTime() ||
                        f.FileModificationTime != result.LastWriteTime.ToUniversalTime() ||
                        f.MetadataJson != result.MetadataJson || f.IsVideo != result.IsVideo || f.PHash != result.PHash ||
                        f.Thumbnail != result.Thumbnail || f.PreviewImagesData != result.PreviewImagesData)
                        .ExecuteUpdateAsync(s => s
                        .SetProperty(f => f.Size, result.Size).SetProperty(f => f.Hash, result.FileHash)
                        .SetProperty(f => f.IsMissing, false).SetProperty(f => f.FileIdentity, identity)
                        .SetProperty(f => f.FileCreationTime, result.CreationTime.ToUniversalTime())
                        .SetProperty(f => f.FileModificationTime, result.LastWriteTime.ToUniversalTime())
                        .SetProperty(f => f.MetadataJson, result.MetadataJson).SetProperty(f => f.IsVideo, result.IsVideo)
                        .SetProperty(f => f.PHash, result.PHash).SetProperty(f => f.Thumbnail, result.Thumbnail)
                        .SetProperty(f => f.PreviewImagesData, result.PreviewImagesData), token);
                }
                else if (record.FileIdentity == null && identity != null)
                {
                    var hash = await lease.ReadAsync(async () =>
                    {
                        using var input = WindowsFiles.OpenRead(LibraryPaths.Resolve(root, record.RelativePath, contentOnly: true));
                        return await HashService.CalculateSha256Async(input, token);
                    });
                    using var current = WindowsFiles.OpenRead(LibraryPaths.Resolve(root, record.RelativePath, contentOnly: true));
                    if (hash == record.Hash && current.Length == size && File.GetLastWriteTimeUtc(current.SafeFileHandle) == modified &&
                        WindowsFiles.Identity(current.SafeFileHandle) == identity)
                        await Unchanged(db, record).ExecuteUpdateAsync(s => s.SetProperty(f => f.FileIdentity, identity), token);
                }
            }
            catch (IOException ex) when (lease.IsHeld)
            {
                var attempts = _retries.AddOrUpdate(path, 1, (_, value) => value + 1);
                if (attempts <= 3) Write(new(root, NewPath: path));
                else if (attempts == 4) MonitoringError?.Invoke(this, new("文件被占用，待下次变更或手动刷新重试", ex));
            }
        }
        // Metadata/path changes cannot create orphan tags; avoid global cleanup for each event.
        if (!retryPreviews && scanAll) await db.Tags.Where(t => !t.Files.Any()).ExecuteDeleteAsync(token);
        if (!retryPreviews && root == _root)
        {
            // Imports/deletes may have committed while analysis was running.
            paths = (await db.Files.Select(f => f.RelativePath).ToListAsync(token))
                .Select(p => Path.GetFullPath(Path.Combine(root, p))).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var untouched = scanAll ? Enumerable.Empty<string>() : UntrackedFiles.Where(p => !scopes.Any(scope => IsWithin(p, scope)));
            UntrackedFiles = untouched.Concat(filesOnDisk.Where(p => File.Exists(p) && !paths.Contains(Path.GetFullPath(p))))
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        }
        if (full || retryPreviews)
        {
            progress?.Report(new("整理数据库日志", inventory.Count, inventory.Count));
            await TryTruncateWalAsync(db, token);
        }
        progress?.Report(new("核对完成", inventory.Count, inventory.Count));
    }

    private static async Task TryTruncateWalAsync(LibraryDbContext db, CancellationToken token)
    {
        // Pooled connections keep the WAL alive. Automatic checkpoints reuse its
        // allocation; an explicit TRUNCATE returns the disk space after generation.
        await db.Database.OpenConnectionAsync(token);
        try
        {
            using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            command.CommandTimeout = 1;
            // A busy result (1) is normal while another connection holds a read
            // snapshot. Leave its WAL intact and retry on the next generation.
            await command.ExecuteScalarAsync(token);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
        {
            // A concurrent checkpoint/transaction must not fail completed analysis.
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    private static IQueryable<FileRecord> Inventory(LibraryDbContext db) => db.Files.AsNoTracking().Select(f => new FileRecord
    {
        Id = f.Id, RelativePath = f.RelativePath, Size = f.Size, FileModificationTime = f.FileModificationTime,
        Hash = f.Hash, IsMissing = f.IsMissing, FileIdentity = f.FileIdentity, MetadataJson = f.MetadataJson,
        IsVideo = f.IsVideo, AddedAt = f.AddedAt
    });

    private static IQueryable<FileRecord> Unchanged(LibraryDbContext db, FileRecord record) => db.Files.Where(f =>
        f.Id == record.Id && f.RelativePath == record.RelativePath && f.Hash == record.Hash && f.Size == record.Size &&
        f.FileModificationTime == record.FileModificationTime && f.FileIdentity == record.FileIdentity &&
        f.IsMissing == record.IsMissing && f.AddedAt == record.AddedAt && f.MetadataJson == record.MetadataJson);

    private static bool NeedsVisualUpgrade(FileRecord record)
    {
        if (record.IsVideo || !MetadataExtractionService.IsSupportedImage(Path.GetExtension(record.RelativePath))) return false;
        try { return JObject.Parse(record.MetadataJson)["VisualAlgorithm"]?.Value<string>() != MetadataExtractionService.VisualAlgorithm; }
        catch (Newtonsoft.Json.JsonException) { return true; }
    }

    private static bool HasRetryablePreviewFailure(string metadata)
    {
        try
        {
            var json = JObject.Parse(metadata);
            return json["PreviewStatus"] is { Type: Newtonsoft.Json.Linq.JTokenType.String } status && status.Value<string>() == "Failed" &&
                json["PreviewError"] is JObject error && error["Retryable"] is { Type: Newtonsoft.Json.Linq.JTokenType.Boolean } retryable &&
                retryable.Value<bool>();
        }
        catch (Newtonsoft.Json.JsonException) { return false; }
    }

    private static bool IsWithin(string path, string scope) => path.Equals(scope, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.TrimEndingDirectorySeparator(scope) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static List<string> CollapseScopes(IEnumerable<string> paths)
    {
        var scopes = new List<string>();
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p.Length))
            if (!scopes.Any(scope => IsWithin(path, scope))) scopes.Add(path);
        return scopes;
    }

    private static IEnumerable<string> EnumerateAffectedFiles(string root, IEnumerable<string> scopes, CancellationToken token)
    {
        foreach (var scope in scopes)
        {
            token.ThrowIfCancellationRequested();
            string safe;
            try { safe = LibraryPaths.Resolve(root, Path.GetRelativePath(root, scope), contentOnly: true); }
            catch (UnsafeLibraryPathException) { continue; }
            if (Directory.Exists(safe))
            {
                foreach (var file in EnumerateExternalFiles(root, safe, token)) yield return file;
            }
            else if (File.Exists(safe) && !safe.EndsWith(".library", StringComparison.OrdinalIgnoreCase)) yield return safe;
        }
    }

    private static string? FindContentPath(string root, string relativePath)
    {
        try
        {
            var path = LibraryPaths.Resolve(root, relativePath, contentOnly: true);
            return File.GetAttributes(path).HasFlag(FileAttributes.Directory) ? null : path;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or UnsafeLibraryPathException)
        {
            return null;
        }
    }

    private static IEnumerable<string> EnumerateExternalFiles(string root, string? start = null, CancellationToken token = default)
    {
        var pending = new Stack<string>(); pending.Push(start ?? root);
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        while (pending.TryPop(out var folder))
        {
            token.ThrowIfCancellationRequested();
            foreach (var path in Directory.EnumerateFiles(folder, "*", options))
            {
                token.ThrowIfCancellationRequested();
                if (!path.EndsWith(".library", StringComparison.OrdinalIgnoreCase)) yield return path;
            }
            foreach (var directory in Directory.EnumerateDirectories(folder, "*", options))
                if (!directory.Equals(Path.Combine(root, "TagEverythingData"), StringComparison.OrdinalIgnoreCase)) pending.Push(directory);
        }
    }
    public async Task StopAsync()
    {
        Dispose();
        await _worker.ConfigureAwait(false);
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _watcher.Dispose();
        _changes.Writer.TryComplete();
        _stop.Cancel();
    }
}
