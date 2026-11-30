using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Data;
using TagEverything.Core.Models;
using TagEverything.Core.Services;

var count = args.Length > 0 ? int.Parse(args[0]) : 10000;
var output = args.Length > 1 ? Path.GetFullPath(args[1]) : null;
var mixed = args.Contains("--mixed");
var root = Path.Combine(Path.GetTempPath(), "TagEverythingBenchmark-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    await using var db = new LibraryDbContext(root);
    await db.Database.MigrateAsync();
    var tag = new Tag { Name = "benchmark" };
    var sampleThumbnail = new byte[mixed ? 256 : 4096];
    db.Files.AddRange(Enumerable.Range(0, count).Select(i => new FileRecord
    {
        OriginalName = $"sample-{i:D6}" + (mixed ? new[] { ".jpg", ".mp4", ".pdf", ".txt", ".png" }[i % 5] : ".jpg"),
        RelativePath = $"sample-{i:D6}.dat", Hash = i.ToString(), IsVideo = mixed && i % 5 == 1,
        MetadataJson = mixed && i % 5 == 1 ? $"{{\"Duration\":{90 + i % 300},\"DHashes\":[\"1\",\"2\",\"3\"]}}" : "{}",
        PHash = mixed && i % 5 == 1 ? 1UL : 0UL, AddedAt = DateTime.UnixEpoch.AddSeconds(i),
        Size = 1024L * (i + 1), Tags = { tag }, Thumbnail = sampleThumbnail
    }));
    await db.SaveChangesAsync();
    db.ChangeTracker.Clear();
    var catalog = new FileCatalogService();
    await catalog.LoadPageAsync(db, "sample", ["benchmark"], 1);
    var measurements = new List<double>();
    var allocated = GC.GetTotalAllocatedBytes(true);
    for (var i = 0; i < 30; i++)
    {
        var clock = Stopwatch.StartNew();
        var page = await catalog.LoadPageAsync(db, "sample", ["benchmark"], 1 + i % Math.Max(1, count / 100));
        if (page.Files.Any(f => f.Thumbnail != null)) throw new Exception("Catalog loaded thumbnail BLOBs eagerly.");
        measurements.Add(clock.Elapsed.TotalMilliseconds);
    }
    measurements.Sort();
    var catalogAllocated = GC.GetTotalAllocatedBytes(true) - allocated;
    var duplicateTimes = new List<double>();
    if (mixed)
    {
        var detector = new DuplicateDetectionService();
        for (var i = 0; i < 10; i++)
        {
            var timer = Stopwatch.StartNew();
            await detector.FindDuplicateAsync(db, "not-present", 1, visualHashes: [1, 2, 3], isVideo: true,
                metadataJson: "{\"Duration\":100,\"DHashes\":[\"1\",\"2\",\"3\"]}");
            duplicateTimes.Add(timer.Elapsed.TotalMilliseconds);
        }
        duplicateTimes.Sort();
    }
    var result = new
    {
        RecordedAtUtc = DateTime.UtcNow, Runtime = Environment.Version.ToString(), OS = Environment.OSVersion.ToString(),
        FileCount = count, ThumbnailBytesPerFile = sampleThumbnail.Length, PageSize = 100, Iterations = measurements.Count,
        MedianMilliseconds = measurements[measurements.Count / 2], P95Milliseconds = measurements[(int)(measurements.Count * .95)],
        AllocatedBytesPerPage = catalogAllocated / measurements.Count,
        Dataset = mixed ? "100k mixed JPG/MP4/PDF/TXT/PNG, 256-byte thumbnail placeholders; 20% video" : "JPEG catalog",
        SimilarityMedianMilliseconds = duplicateTimes.Count == 0 ? (double?)null : duplicateTimes[duplicateTimes.Count / 2],
        SimilarityP95Milliseconds = duplicateTimes.Count == 0 ? (double?)null : duplicateTimes[^1],
        Scope = "SQLite catalog count + filtered metadata/tag page. Excludes UI, disk media decoding and library seeding."
    };
    var json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
    Console.WriteLine(json);
    if (output != null) { Directory.CreateDirectory(Path.GetDirectoryName(output)!); await File.WriteAllTextAsync(output, json); }
}
finally
{
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    if (Path.GetFullPath(root).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)) Directory.Delete(root, true);
}
