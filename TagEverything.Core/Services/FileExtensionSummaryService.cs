using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Data;

namespace TagEverything.Core.Services;

public sealed class FileExtensionSummaryService
{
    private sealed class Revision
    {
        public string CacheEpoch { get; set; } = "";
        public long ExtensionRevision { get; set; }
    }

    private readonly AsyncLruCache<(string Root, string Epoch, long Revision), IReadOnlyList<string>> _cache =
        new(16, 1024 * 1024, (_, extensions) => extensions.Sum(e => 24L + e.Length * 2));

    // SQLite's async APIs may execute synchronously, so keep even the initial query off the UI thread.
    public Task<IReadOnlyList<string>> ReadAsync(string root, CancellationToken token = default) => Task.Run(async () =>
    {
        await using var db = new LibraryDbContext(root);
        var revision = await db.Database.SqlQueryRaw<Revision>(
            "SELECT CacheEpoch, ExtensionRevision FROM LibraryState WHERE Id=1").SingleAsync(token);
        var key = (Path.GetFullPath(root).ToUpperInvariant(), revision.CacheEpoch, revision.ExtensionRevision);
        return await _cache.GetAsync(key, async sharedToken =>
        {
            await using var reader = new LibraryDbContext(root);
            var extensions = await reader.Files.AsNoTracking()
                .Select(f => EF.Functions.Collate(f.FileExtension, "NOCASE"))
                .Distinct().ToListAsync(sharedToken);
            return Array.AsReadOnly(extensions.Select(e => e.ToUpperInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(e => e, StringComparer.OrdinalIgnoreCase).ToArray());
        }, token);
    }, token);
}
