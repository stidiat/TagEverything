using System.Numerics;
using Newtonsoft.Json.Linq;
using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Data;
using TagEverything.Core.Models;

namespace TagEverything.Core.Services;

public sealed record LibraryDuplicateGroup(bool IsExact, IReadOnlyList<FileRecord> Files)
{
    public string Title => $"{(IsExact ? "完全重复" : "画面相似")} · {Files.Count} 个文件";
    public string Description => Files[0].OriginalName;
}

public sealed record LibraryDuplicateResult(IReadOnlyList<LibraryDuplicateGroup> Groups, int FileCount, int VisualFileCount);
public sealed record DuplicateScanProgress(int Completed, int Total);

/// <summary>Groups a catalog snapshot without reading media or loading preview blobs.</summary>
public sealed class LibraryDuplicateService
{
    public async Task<LibraryDuplicateResult> ScanAsync(LibraryDbContext db, int threshold = 10,
        ISet<string>? dismissedPairs = null, IProgress<DuplicateScanProgress>? progress = null,
        CancellationToken token = default)
    {
        threshold = Math.Clamp(threshold, 0, 64);
        var files = await db.Files.AsNoTracking().Where(f => !f.IsMissing).OrderBy(f => f.Id)
            .Select(f => new FileRecord
            {
                Id = f.Id, OriginalName = f.OriginalName, SavedName = f.SavedName, RelativePath = f.RelativePath,
                Hash = f.Hash, Size = f.Size, FileIdentity = f.FileIdentity, PHash = f.PHash, IsVideo = f.IsVideo,
                MetadataJson = f.MetadataJson, AddedAt = f.AddedAt,
                FileCreationTime = f.FileCreationTime, FileModificationTime = f.FileModificationTime,
                Tags = f.Tags.ToList()
            }).ToListAsync(token);
        var exact = files.Where(f => !string.IsNullOrWhiteSpace(f.Hash)).GroupBy(f => f.Hash, StringComparer.Ordinal)
            .Where(g => g.Count() > 1).Select(g => new LibraryDuplicateGroup(true, g.ToList())).ToList();
        // Identical content shares features and feedback. Compare one representative per content hash.
        var visual = files.Select(f =>
        {
            token.ThrowIfCancellationRequested();
            return new VisualFile(f, DuplicateDetectionService.ReadHashes(f.MetadataJson, f.PHash), ReadDuration(f.MetadataJson));
        }).ToList();
        var buckets = visual.GroupBy(f => string.IsNullOrWhiteSpace(f.File.Hash) ? $"id:{f.File.Id}" : "hash:" + f.File.Hash)
            .Select(g => g.OrderByDescending(f => f.Hashes.Count).ToList()).Where(g => g[0].Hashes.Count > 0).ToList();
        var parents = Enumerable.Range(0, buckets.Count).ToArray();
        int Root(int i)
        {
            while (parents[i] != i) { parents[i] = parents[parents[i]]; i = parents[i]; }
            return i;
        }
        var images = new HashTree();
        var videos = new HashTree();
        progress?.Report(new(0, buckets.Count));
        for (var i = 0; i < buckets.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var current = buckets[i][0];
            var tree = current.File.IsVideo ? videos : images;
            // A matching pair must pass the first-frame threshold, so a Hamming metric tree
            // safely narrows candidates before the existing multi-frame comparison.
            foreach (var j in tree.Find(current.Hashes[0], threshold, token))
            {
                token.ThrowIfCancellationRequested();
                var other = buckets[j][0];
                if (dismissedPairs?.Contains(SimilarityFeedbackService.PairKey(current.File.Hash, other.File.Hash)) == true) continue;
                if (current.File.IsVideo && current.Duration is double a && other.Duration is double b &&
                    Math.Abs(a - b) > Math.Max(10, Math.Min(a, b) * .2)) continue;
                if (DuplicateDetectionService.Compare(current.Hashes, other.Hashes, threshold).HasValue)
                    parents[Root(i)] = Root(j);
            }
            tree.Add(current.Hashes[0], i);
            if (i % 128 == 0 || i == buckets.Count - 1) progress?.Report(new(i + 1, buckets.Count));
        }
        var similar = Enumerable.Range(0, buckets.Count).GroupBy(Root).Where(g => g.Count() > 1)
            .Select(g => new LibraryDuplicateGroup(false, g.SelectMany(i => buckets[i]).Select(v => v.File).OrderBy(f => f.Id).ToList()));
        var groups = exact.Concat(similar).OrderByDescending(g => g.IsExact).ThenByDescending(g => g.Files.Count)
            .ThenBy(g => g.Files[0].Id).ToList();
        token.ThrowIfCancellationRequested();
        return new(groups, files.Count, visual.Count(f => f.Hashes.Count > 0));
    }

    private static double? ReadDuration(string json)
    {
        try
        {
            var value = JObject.Parse(json)["Duration"];
            if (value?.Type is JTokenType.Float or JTokenType.Integer &&
                value.Value<double>() is > 0 and var seconds && double.IsFinite(seconds)) return seconds;
        }
        catch (Newtonsoft.Json.JsonException) { }
        return null;
    }

    private sealed record VisualFile(FileRecord File, IReadOnlyList<ulong> Hashes, double? Duration);

    private sealed class HashTree
    {
        private sealed class Node(ulong hash, int index)
        {
            public ulong Hash { get; } = hash;
            public List<int> Indices { get; } = [index];
            public Dictionary<int, Node> Children { get; } = [];
        }
        private Node? _root;
        public void Add(ulong hash, int index)
        {
            if (_root == null) { _root = new(hash, index); return; }
            var node = _root;
            while (true)
            {
                var distance = BitOperations.PopCount(hash ^ node.Hash);
                if (distance == 0) { node.Indices.Add(index); return; }
                if (!node.Children.TryGetValue(distance, out var next)) { node.Children[distance] = new(hash, index); return; }
                node = next;
            }
        }
        public IEnumerable<int> Find(ulong hash, int threshold, CancellationToken token)
        {
            if (_root == null) yield break;
            var pending = new Stack<Node>(); pending.Push(_root);
            while (pending.TryPop(out var node))
            {
                token.ThrowIfCancellationRequested();
                var distance = BitOperations.PopCount(hash ^ node.Hash);
                if (distance <= threshold) foreach (var index in node.Indices) yield return index;
                foreach (var (edge, child) in node.Children)
                    if (edge >= distance - threshold && edge <= distance + threshold) pending.Push(child);
            }
        }
    }
}
