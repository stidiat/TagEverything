using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Data;
using TagEverything.Core.Models;

namespace TagEverything.Core.Services;

public sealed record FilePage(IReadOnlyList<FileRecord> Files, int Page, int TotalPages, int TotalFiles);
public enum FileSortField { AddedAt, Name, Size, FileType, CreationTime }

public sealed class FileCatalogService
{
    public async Task<FilePage> LoadPageAsync(LibraryDbContext db, string? text, IEnumerable<string> tags,
        int requestedPage, int pageSize = 100, CancellationToken token = default,
        FileSortField sortBy = FileSortField.AddedAt, bool descending = true, FileSearchOptions? filters = null)
    {
        pageSize = Math.Clamp(pageSize, 1, 500);
        var query = FileSearchService.ApplyFilters(db.Files.AsNoTracking(), text, tags, filters);
        var count = await query.CountAsync(token);
        var pages = Math.Max(1, (int)Math.Ceiling(count / (double)pageSize));
        var page = Math.Clamp(requestedPage, 1, pages);
        var ordered = (sortBy, descending) switch
        {
            (FileSortField.Name, false) => query.OrderBy(f => EF.Functions.Collate(f.OriginalName, "NOCASE")),
            (FileSortField.Name, true) => query.OrderByDescending(f => EF.Functions.Collate(f.OriginalName, "NOCASE")),
            (FileSortField.Size, false) => query.OrderBy(f => f.Size),
            (FileSortField.Size, true) => query.OrderByDescending(f => f.Size),
            (FileSortField.FileType, false) => query.OrderBy(f => EF.Functions.Collate(f.FileExtension, "NOCASE")),
            (FileSortField.FileType, true) => query.OrderByDescending(f => EF.Functions.Collate(f.FileExtension, "NOCASE")),
            (FileSortField.CreationTime, false) => query.OrderBy(f => f.FileCreationTime),
            (FileSortField.CreationTime, true) => query.OrderByDescending(f => f.FileCreationTime),
            (_, false) => query.OrderBy(f => f.AddedAt),
            _ => query.OrderByDescending(f => f.AddedAt)
        };
        // A unique tie-breaker keeps equal values stable across page boundaries.
        var files = await (descending ? ordered.ThenByDescending(f => f.Id) : ordered.ThenBy(f => f.Id))
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(f => new FileRecord
            {
                Id = f.Id, OriginalName = f.OriginalName, SavedName = f.SavedName, RelativePath = f.RelativePath,
                Size = f.Size, Hash = f.Hash, FileIdentity = f.FileIdentity, IsMissing = f.IsMissing,
                PHash = f.PHash, IsVideo = f.IsVideo, AddedAt = f.AddedAt,
                FileCreationTime = f.FileCreationTime, FileModificationTime = f.FileModificationTime,
                MetadataJson = f.MetadataJson, Tags = f.Tags.ToList()
            }).ToListAsync(token);
        return new(files, page, pages, count);
    }
}
