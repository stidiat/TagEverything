using System.Globalization;
using System.Numerics;
using Newtonsoft.Json.Linq;
using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Data;
using TagEverything.Core.Models;

namespace TagEverything.Core.Services;

public sealed record DuplicateDetectionResult(FileRecord? File, bool IsExact, int? HammingDistance = null);

public class DuplicateDetectionService
{
    private sealed record VisualFeatures(IReadOnlyList<ulong> Hashes, double? Duration);
    private readonly AsyncLruCache<(string Json, ulong Fallback), VisualFeatures> _features = new(2048, 8 * 1024 * 1024,
        (key, value) => key.Json.Length * 2L + value.Hashes.Count * 8L + 64);

    private Task<VisualFeatures> ReadFeaturesAsync(string json, ulong fallback, CancellationToken token)
        => _features.GetAsync((json, fallback), () =>
        {
            double? duration = null;
            try
            {
                var value = JObject.Parse(json)["Duration"];
                if (value?.Type is JTokenType.Float or JTokenType.Integer && value.Value<double>() is > 0 and var seconds && double.IsFinite(seconds)) duration = seconds;
            }
            catch (Newtonsoft.Json.JsonException) { }
            return Task.FromResult(new VisualFeatures(ReadHashes(json, fallback), duration));
        }, token);
    public static IReadOnlyList<ulong> ReadHashes(string metadata, ulong fallback)
    {
        try
        {
            var values = JObject.Parse(metadata)["DHashes"]?.Values<string>()
                .Where(s => s != null).Select(s => ulong.Parse(s!, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToList();
            if (values is { Count: > 0 }) return values;
        }
        catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or FormatException or OverflowException) { }
        return fallback == 0 ? Array.Empty<ulong>() : new[] { fallback };
    }

    public static int? Compare(IReadOnlyList<ulong> left, IReadOnlyList<ulong> right, int threshold)
    {
        if (left.Count == 0 || right.Count == 0) return null;
        // Never compare a three-frame video against a single legacy frame as if equally reliable.
        if ((left.Count > 1) != (right.Count > 1)) return null;
        var count = Math.Min(left.Count, right.Count);
        var distances = Enumerable.Range(0, count).Select(i => BitOperations.PopCount(left[i] ^ right[i])).ToList();
        return distances.All(d => d <= threshold) ? (int)Math.Round(distances.Average()) : null;
    }

    public async Task<DuplicateDetectionResult> FindDuplicateAsync(LibraryDbContext dbContext, string fileHash, ulong pHash,
        CancellationToken cancellationToken = default, IReadOnlyList<ulong>? visualHashes = null,
        bool? isVideo = null, int similarityThreshold = 10, ISet<string>? dismissedPairs = null, string? metadataJson = null)
    {
        similarityThreshold = Math.Clamp(similarityThreshold, 0, 64);
        var available = dbContext.Files.AsNoTracking().Where(f => !f.IsMissing);
        var exact = await available.FirstOrDefaultAsync(f => f.Hash == fileHash, cancellationToken);
        if (exact != null) return new(exact, true, 0);
        var incoming = visualHashes ?? (pHash == 0 ? Array.Empty<ulong>() : new[] { pHash });
        if (incoming.Count == 0) return new(null, false);
        int? bestId = null;
        var bestDistance = int.MaxValue;
        var query = isVideo.HasValue
            ? dbContext.Files.FromSqlInterpolated($"SELECT * FROM Files WHERE IsMissing=0 AND HasVisualFeatures=1 AND IsVideo={isVideo.Value}").AsNoTracking()
            : dbContext.Files.FromSqlRaw("SELECT * FROM Files WHERE IsMissing=0 AND HasVisualFeatures=1").AsNoTracking();
        if (isVideo == true && metadataJson != null && (await ReadFeaturesAsync(metadataJson, pHash, cancellationToken)).Duration is double duration)
        {
            // Keep legacy/unknown durations eligible. A different cut can vary a little in length.
            var tolerance = Math.Max(10, duration * .2);
            var minimum = Math.Max(0, duration - tolerance);
            var maximum = duration + tolerance;
            query = query.Where(f => f.MediaDurationSeconds == null || (f.MediaDurationSeconds >= minimum && f.MediaDurationSeconds <= maximum));
        }
        if (isVideo.HasValue) query = query.Where(f => f.IsVideo == isVideo.Value);
        await foreach (var candidate in query.Select(f => new { f.Id, f.Hash, f.PHash, f.VisualHashesJson }).AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            if (dismissedPairs?.Contains(SimilarityFeedbackService.PairKey(fileHash, candidate.Hash)) == true) continue;
            var features = await ReadFeaturesAsync("{\"DHashes\":" + (candidate.VisualHashesJson ?? "[]") + "}", candidate.PHash, cancellationToken);
            var distance = Compare(incoming, features.Hashes, similarityThreshold);
            if (distance.HasValue && distance.Value < bestDistance) { bestId = candidate.Id; bestDistance = distance.Value; }
        }
        var match = bestId.HasValue ? await available.FirstOrDefaultAsync(f => f.Id == bestId, cancellationToken) : null;
        return new(match, false, match == null ? null : bestDistance);
    }
}
