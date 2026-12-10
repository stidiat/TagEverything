using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Models;

namespace TagEverything.Core.Services;

public static class FileSearchService
{
    public static IQueryable<FileRecord> ApplyFilters(
        IQueryable<FileRecord> query, string? searchText, IEnumerable<string> selectedTags, FileSearchOptions? options = null)
    {
        if (options != null)
        {
            if (options.Extension != null)
            {
                var extension = options.Extension.Trim().TrimStart('.');
                query = query.Where(f => EF.Functions.Collate(f.FileExtension, "NOCASE") == extension);
            }
            if (options.MinimumBytes is long min) query = query.Where(f => f.Size >= min);
            if (options.MaximumBytes is long max) query = query.Where(f => f.Size <= max);
            if (options.CreatedFromUtc is DateTime from) query = query.Where(f => f.FileCreationTime >= from);
            if (options.CreatedBeforeUtc is DateTime before) query = query.Where(f => f.FileCreationTime < before);
            if (options.OnlyUntagged) query = query.Where(f => !f.Tags.Any());
            if (options.OnlyMissing) query = query.Where(f => f.IsMissing);
        }
        foreach (var tag in selectedTags.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            query = query.Where(f => f.Tags.Any(t => EF.Functions.Collate(t.Name, "NOCASE") == tag));
        }

        foreach (var keyword in (searchText ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var isTag = keyword.StartsWith('#');
            var text = isTag ? keyword[1..] : keyword;
            if (text.Length == 0) continue;

            // Search user text literally, including SQL LIKE metacharacters.
            var pattern = "%" + text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            query = isTag
                ? query.Where(f => f.Tags.Any(t => EF.Functions.Like(t.Name, pattern, "\\")))
                : query.Where(f => EF.Functions.Like(f.OriginalName, pattern, "\\"));
        }

        return query;
    }
}
