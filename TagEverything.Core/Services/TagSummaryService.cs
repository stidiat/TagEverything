using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Data;

namespace TagEverything.Core.Services;

public sealed record TagCount(int Id, string Name, int Count);
public sealed class TagSummaryService
{
    private sealed class Revision { public string CacheEpoch { get; set; } = ""; public long TagRevision { get; set; } }
    private readonly AsyncLruCache<(string Root, string Epoch, long Revision), IReadOnlyList<TagCount>> _cache = new(16, 4 * 1024 * 1024,
        (_, counts) => counts.Sum(t => 32L + t.Name.Length * 2));
    public async Task<IReadOnlyList<TagCount>> ReadAsync(string root, CancellationToken token = default)
    {
        await using var db = new LibraryDbContext(root);
        var revision = await db.Database.SqlQueryRaw<Revision>("SELECT CacheEpoch, TagRevision FROM LibraryState WHERE Id=1").SingleAsync(token);
        var key = (Path.GetFullPath(root).ToUpperInvariant(), revision.CacheEpoch, revision.TagRevision);
        return await _cache.GetAsync(key, async sharedToken =>
        {
            await using var reader = new LibraryDbContext(root);
            return await reader.Tags.AsNoTracking().Where(t => t.Files.Any()).OrderByDescending(t => t.Files.Count).ThenBy(t => t.Name)
                .Select(t => new TagCount(t.Id, t.Name, t.Files.Count)).ToListAsync(sharedToken);
        }, token);
    }
}
