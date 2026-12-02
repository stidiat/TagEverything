using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Data;
using TagEverything.Core.Models;
using TagEverything.Core.Services;

namespace TagEverything.Tests;

public sealed class LibraryDuplicateTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly LibraryDbContext _db;
    public LibraryDuplicateTests()
    {
        _connection.Open();
        _db = new(new DbContextOptionsBuilder<LibraryDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
    }
    private async Task Add(params FileRecord[] files)
    {
        _db.Files.AddRange(files);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }
    private static FileRecord File(string hash, ulong visual = 0, bool video = false, string metadata = "{}") =>
        new() { OriginalName = hash + (video ? ".mp4" : ".jpg"), Hash = hash, PHash = visual, IsVideo = video, MetadataJson = metadata };

    [Fact]
    public async Task ExactGroupsExcludeMissingAndEmptyHashesAndDoNotLoadPreviewBlobs()
    {
        await Add(File("same"), WithPreview(), Missing(), File(""), File(""), File("unique"));
        var result = await new LibraryDuplicateService().ScanAsync(_db);
        var group = Assert.Single(result.Groups);
        Assert.True(group.IsExact);
        Assert.Equal(2, group.Files.Count);
        Assert.All(group.Files, f => { Assert.Null(f.Thumbnail); Assert.Null(f.PreviewImagesData); });
        Assert.Equal(5, result.FileCount);
        Assert.Empty(_db.ChangeTracker.Entries());

        FileRecord WithPreview() => new() { Hash = "same", Thumbnail = new byte[1000], PreviewImagesData = new byte[2000] };
        FileRecord Missing() => new() { Hash = "same", IsMissing = true };
    }

    [Fact]
    public async Task SimilarGroupsIncludeTransitiveLinksAndExactCopiesWithoutFeatures()
    {
        await Add(File("a", 1), File("a"), File("b", 3), File("c", 7), File("unrelated", ulong.MaxValue));
        var result = await new LibraryDuplicateService().ScanAsync(_db, 1);
        Assert.Equal(2, result.Groups.Count);
        Assert.Equal(2, result.Groups.Single(g => g.IsExact).Files.Count);
        Assert.Equal(new[] { "a", "a", "b", "c" }, result.Groups.Single(g => !g.IsExact).Files.Select(f => f.Hash));
    }

    [Fact]
    public async Task DismissalSplitsSimilarGroupsButDoesNotSuppressExactMatches()
    {
        await Add(File("a", 1), File("a", 1), File("b", 3), File("c", 7));
        var dismissed = new HashSet<string> { SimilarityFeedbackService.PairKey("b", "a"), SimilarityFeedbackService.PairKey("a", "a") };
        var result = await new LibraryDuplicateService().ScanAsync(_db, 1, dismissed);
        Assert.Equal(2, result.Groups.Count);
        Assert.Equal(new[] { "b", "c" }, result.Groups.Single(g => !g.IsExact).Files.Select(f => f.Hash));
        Assert.Equal(2, result.Groups.Single(g => g.IsExact).Files.Count);
    }

    [Fact]
    public async Task VideoComparisonChecksAllFramesDurationAndMediaKind()
    {
        await Add(File("image", 1),
            File("one", video: true, metadata: "{\"DHashes\":[\"1\",\"2\",\"4\"],\"Duration\":100}"),
            File("two", video: true, metadata: "{\"DHashes\":[\"3\",\"6\",\"C\"],\"Duration\":105}"),
            File("wrong-last-frame", video: true, metadata: "{\"DHashes\":[\"1\",\"2\",\"FFFFFFFFFFFFFFFF\"],\"Duration\":100}"),
            File("too-long", video: true, metadata: "{\"DHashes\":[\"1\",\"2\",\"4\"],\"Duration\":400}"),
            File("legacy", 1, true));
        var result = await new LibraryDuplicateService().ScanAsync(_db, 1);
        Assert.Equal(new[] { "one", "two" }, Assert.Single(result.Groups).Files.Select(f => f.Hash));
    }

    [Fact]
    public async Task ZeroValuedVisualHashesAndMalformedMetadataAreHandled()
    {
        await Add(File("a", metadata: "{\"DHashes\":[\"0\"]}"), File("b", metadata: "{\"DHashes\":[\"0\"]}"),
            File("bad", metadata: "{broken"), File("fallback", 3, metadata: "{\"DHashes\":[\"oops\"]}"));
        var result = await new LibraryDuplicateService().ScanAsync(_db, 0);
        Assert.Equal(new[] { "a", "b" }, Assert.Single(result.Groups).Files.Select(f => f.Hash));
        Assert.Equal(3, result.VisualFileCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(10)]
    [InlineData(64)]
    public async Task IndexedGroupingAgreesWithExhaustivePairComparison(int threshold)
    {
        var random = new Random(812);
        var hashes = Enumerable.Range(0, 160).Select(_ => (ulong)random.NextInt64()).ToList();
        hashes.AddRange(hashes.Take(30).Select(h => h ^ 7));
        await Add(hashes.Select((h, i) => File(i.ToString(), h)).ToArray());
        var result = await new LibraryDuplicateService().ScanAsync(_db, threshold);
        var adjacency = hashes.Select(_ => new List<int>()).ToArray();
        for (var i = 0; i < hashes.Count; i++)
            for (var j = i + 1; j < hashes.Count; j++)
                if (System.Numerics.BitOperations.PopCount(hashes[i] ^ hashes[j]) <= threshold)
                { adjacency[i].Add(j); adjacency[j].Add(i); }
        var expected = new List<string>();
        var seen = new HashSet<int>();
        for (var i = 0; i < hashes.Count; i++)
        {
            if (!seen.Add(i)) continue;
            var component = new List<int>(); var pending = new Queue<int>(); pending.Enqueue(i);
            while (pending.TryDequeue(out var current))
            {
                component.Add(current);
                foreach (var next in adjacency[current]) if (seen.Add(next)) pending.Enqueue(next);
            }
            if (component.Count > 1) expected.Add(string.Join(",", component.Order()));
        }
        Assert.Equal(expected.Order(), result.Groups.Select(g => string.Join(",", g.Files.Select(f => int.Parse(f.Hash)).Order())).Order());
    }

    [Fact]
    public async Task ScanningCanBeCancelledDuringComparison()
    {
        await Add(Enumerable.Range(1, 500).Select(i => File(i.ToString(), (ulong)i)).ToArray());
        using var stop = new CancellationTokenSource();
        var progress = new CancelProgress(stop);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new LibraryDuplicateService().ScanAsync(_db, 10, progress: progress, token: stop.Token));
        Assert.True(progress.Called);
    }
    private sealed class CancelProgress(CancellationTokenSource stop) : IProgress<DuplicateScanProgress>
    {
        public bool Called { get; private set; }
        public void Report(DuplicateScanProgress value) { if (value.Completed > 0) { Called = true; stop.Cancel(); } }
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); }
}
