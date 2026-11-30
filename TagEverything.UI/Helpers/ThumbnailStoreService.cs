using System.IO;
using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Data;
using TagEverything.Core.Services;

namespace TagEverything.UI.Helpers;

public sealed class ThumbnailStoreService : IDisposable
{
    public event EventHandler? Invalidated;
    public void ClearCache() { _cache.Clear(); Invalidated?.Invoke(this, EventArgs.Empty); }
    public void Dispose() => _cache.Clear();
    private readonly AsyncLruCache<(string Root, int Id, string Revision), byte[]?> _cache = new(256, 32 * 1024 * 1024,
        (_, bytes) => bytes?.LongLength ?? 0);
    private readonly SemaphoreSlim _reads = new(4, 4);
    public async Task<byte[]?> ReadAsync(string root, int id, string revision, CancellationToken token)
    {
        var key = (Path.GetFullPath(root).ToUpperInvariant(), id, revision);
        return await _cache.GetAsync(key, async sharedToken =>
        {
            await _reads.WaitAsync(sharedToken).ConfigureAwait(false);
            try
            {
                return await Task.Run(async () =>
                {
                    await using var db = new LibraryDbContext(root);
                    return await db.Files.AsNoTracking().Where(f => f.Id == id).Select(f => f.Thumbnail).FirstOrDefaultAsync(sharedToken);
                }, sharedToken).ConfigureAwait(false);
            }
            finally { _reads.Release(); }
        }, token);
    }
}
