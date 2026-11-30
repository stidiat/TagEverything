using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Data;
using TagEverything.Core.Models;

namespace TagEverything.Core.Services;

public sealed class TagService
{
    public async Task<TagRenameResult> RenameOrMergeAsync(string root, int sourceId, string targetName, CancellationToken token = default)
    {
        targetName = targetName.Trim();
        if (targetName.Length == 0 || targetName.Any(c => char.IsWhiteSpace(c) || c is ',' or '，'))
            throw new ArgumentException("标签不能为空，也不能包含空格或逗号。");
        using var lease = await LibraryWriteLock.AcquireAsync(root, token);
        var pending = LibraryPaths.Internal(root, ".operations");
        if (Directory.Exists(pending) && Directory.EnumerateFiles(pending, "*.json").Any())
            throw new IOException("请先重新打开库完成操作恢复后再管理标签。");
        await using var db = new LibraryDbContext(root);
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var tags = await db.Tags.ToListAsync(token);
        var source = tags.SingleOrDefault(t => t.Id == sourceId) ?? throw new IOException("该标签已不存在，请刷新标签列表。");
        var target = tags.FirstOrDefault(t => t.Id != sourceId && t.Name.Equals(targetName, StringComparison.OrdinalIgnoreCase));
        if (target == null) { source.Name = targetName; await db.SaveChangesAsync(token); }
        else
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT OR IGNORE INTO FileTags (FilesId, TagsId) SELECT FilesId, {target.Id} FROM FileTags WHERE TagsId={sourceId}", token);
            await db.Tags.Where(t => t.Id == sourceId).ExecuteDeleteAsync(token);
        }
        await transaction.CommitAsync(token);
        return new(sourceId, target?.Id ?? sourceId, target?.Name ?? source.Name);
    }

    public async Task ApplyAsync(LibraryDbContext db, IEnumerable<FileRecord> files,
        IEnumerable<string> add, IEnumerable<string> remove, CancellationToken token = default)
    {
        var additions = add.Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var removals = remove.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            foreach (var tag in file.Tags.Where(t => removals.Contains(t.Name)).ToList()) file.Tags.Remove(tag);
            foreach (var name in additions)
            {
                if (file.Tags.Any(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase))) continue;
                var tag = db.Tags.Local.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase))
                    ?? await db.Tags.FirstOrDefaultAsync(t => EF.Functions.Collate(t.Name, "NOCASE") == name, token);
                if (tag == null) { tag = new Tag { Name = name }; db.Tags.Add(tag); }
                file.Tags.Add(tag);
            }
        }
    }
}

public sealed record TagRenameResult(int SourceId, int TargetId, string Name);

/// <summary>Tracks tag identity across renames, merges and reuse of an earlier name.</summary>
public sealed class TagEditSession(IEnumerable<(int Id, string Name)> tags)
{
    private readonly Dictionary<string, int> _original = tags.ToDictionary(t => t.Name, t => t.Id, StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, string> _names = tags.ToDictionary(t => t.Id, t => t.Name);
    private readonly Dictionary<int, int> _merged = [];
    public void Record(TagRenameResult result)
    {
        if (result.SourceId != result.TargetId) _merged[result.SourceId] = result.TargetId;
        _names[result.TargetId] = result.Name;
    }
    public string Resolve(string name)
    {
        if (!_original.TryGetValue(name, out var id)) return name;
        while (_merged.TryGetValue(id, out var target)) id = target;
        return _names.GetValueOrDefault(id, name);
    }
}
