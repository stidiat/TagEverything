using ImageMagick;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;
using TagEverything.Core.Services;

namespace TagEverything.Tests;

public class MediaOptimizationTests
{
    [Fact]
    public async Task ExifOrientationAndPhysicallyRotatedImageHaveTheSameVisualHash()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        var oriented = Path.Combine(library.Root, "oriented.tiff");
        var normalized = Path.Combine(library.Root, "normalized.tiff");
        using (var image = new MagickImage("gradient:red-black", new MagickReadSettings { Width = 90, Height = 80 }))
        {
            image.Orientation = Orientation.RightTop;
            image.Write(oriented);
        }
        using (var image = new MagickImage(oriented))
        {
            Assert.Equal(Orientation.RightTop, image.Orientation);
            image.AutoOrient(); image.Write(normalized);
        }
        var analysis = new ImportAnalysisService(new(), new());
        var left = await analysis.AnalyzeAsync(oriented);
        var right = await analysis.AnalyzeAsync(normalized);
        Assert.Equal(right.PHash, left.PHash);
        Assert.Single(DuplicateDetectionService.ReadHashes(left.MetadataJson, left.PHash));
        Assert.Equal(MetadataExtractionService.VisualAlgorithm, JObject.Parse(left.MetadataJson)["VisualAlgorithm"]);
        Assert.Equal("Ready", JObject.Parse(left.MetadataJson)["PreviewStatus"]);
    }

    [Fact]
    public async Task PreviewFailuresDistinguishUnsupportedCorruptAndMissingContentAndKeepCancellation()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        var unsupported = Path.Combine(library.Root, "unsupported.jpg");
        await File.WriteAllTextAsync(unsupported, "this is not an image format");
        var service = new MetadataExtractionService();
        var result = await service.ExtractPreviewAsync(unsupported, ".jpg");
        Assert.Equal("Unsupported", result.Status);
        Assert.Equal("UnsupportedFormat", result.Error?.Code);
        Assert.False(result.Error?.Retryable);
        var corrupt = Path.Combine(library.Root, "corrupt.png");
        await File.WriteAllBytesAsync(corrupt, [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 0]);
        var analyzed = await new ImportAnalysisService(new(), service).AnalyzeAsync(corrupt);
        var metadata = JObject.Parse(analyzed.MetadataJson);
        Assert.Equal("Failed", metadata["PreviewStatus"]);
        Assert.Equal("DecodeFailed", metadata["PreviewError"]?["Code"]);
        Assert.True(metadata["PreviewError"]?["Retryable"]?.Value<bool>());
        Assert.NotEmpty(metadata["PreviewError"]?["Message"]?.Value<string>()!);
        var missing = await service.ExtractPreviewAsync(Path.Combine(library.Root, "missing.png"), ".png");
        Assert.Equal("IoError", missing.Error?.Code);
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ExtractPreviewAsync(corrupt, ".png", canceled.Token));
    }

    [Fact]
    public async Task MissingVideoComponentsAreRecordedAsRetryableWithoutRetryingTheDownloadForPreview()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        var source = Path.Combine(library.Root, "video.mp4"); await File.WriteAllTextAsync(source, "video fixture");
        var downloads = 0;
        var media = new MetadataExtractionService(Path.Combine(library.Root, "app"), Path.Combine(library.Root, "cache"),
            _ => { downloads++; return Task.FromException(new IOException("offline")); });
        var analyzed = await new ImportAnalysisService(new(), media).AnalyzeAsync(source);
        var json = JObject.Parse(analyzed.MetadataJson);
        Assert.Equal(1, downloads);
        Assert.Equal("Failed", json["PreviewStatus"]);
        Assert.Equal("ComponentUnavailable", json["PreviewError"]?["Code"]);
        Assert.True(json["PreviewError"]?["Retryable"]?.Value<bool>());
        Assert.Null(analyzed.Thumbnail);
    }

    [Fact]
    public async Task OrdinaryScanUpgradesLegacyImageFeaturesOnceAndRetryOnlyProcessesFailedPreviews()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        var source = Path.Combine(library.Root, "TagEverythingData", "source.png");
        using (var image = new MagickImage("gradient:red-black", new MagickReadSettings { Width = 90, Height = 80 })) image.Write(source);
        var context = await new ImportAnalysisService(new(), new()).AnalyzeAsync(source);
        var legacy = await library.Operations.ImportAsync(library.Root, context, ["keep"]);
        var failed = await library.Operations.ImportAsync(library.Root, context, ["keep"]);
        await using (var db = library.Open())
        {
            await db.Files.Where(f => f.Id == legacy.Id).ExecuteUpdateAsync(s => s
                .SetProperty(f => f.MetadataJson, "{\"VisualAlgorithm\":\"dHash-64\"}"));
            var metadata = JObject.Parse(context.MetadataJson);
            metadata["PreviewStatus"] = "Failed";
            metadata["PreviewError"] = JObject.FromObject(new MediaPreviewError("DecodeFailed", "temporary failure", true));
            await db.Files.Where(f => f.Id == failed.Id).ExecuteUpdateAsync(s => s.SetProperty(f => f.MetadataJson, metadata.ToString())
                .SetProperty(f => f.Thumbnail, (byte[]?)null));
        }
        var media = new RecordingMedia();
        using var monitor = new LibraryMonitorService(library.Root, new(new(), media));
        try
        {
            await monitor.ReconcileAsync(false, null);
            await monitor.ReconcileAsync(false, null);
            Assert.Equal([Path.Combine(library.Root, legacy.RelativePath)], media.Paths);
            await monitor.RetryFailedPreviewsAsync();
            Assert.Equal([Path.Combine(library.Root, legacy.RelativePath), Path.Combine(library.Root, failed.RelativePath)], media.Paths);
            await using var db = library.Open();
            foreach (var record in await db.Files.Include(f => f.Tags).ToListAsync())
            {
                var metadata = JObject.Parse(record.MetadataJson);
                Assert.Equal(MetadataExtractionService.VisualAlgorithm, metadata["VisualAlgorithm"]);
                Assert.Equal("Ready", metadata["PreviewStatus"]);
                Assert.Null(metadata["PreviewError"]);
                Assert.NotNull(record.Thumbnail);
                Assert.Equal("keep", Assert.Single(record.Tags).Name);
            }
        }
        finally { await monitor.StopAsync(); }
    }

    [Fact]
    public async Task DiagnosticsRotateAndDoNotPropagateWriteFailures()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        var logs = Path.Combine(library.Root, "logs");
        var log = new DiagnosticLog(logs, maximumBytes: 600, retainedFiles: 3);
        for (var i = 0; i < 40; i++) log.Write("preview", "file.png", new IOException("failure-" + i));
        Assert.Equal(3, Directory.GetFiles(logs).Length);
        var current = await File.ReadAllLinesAsync(Path.Combine(logs, "diagnostic.log"));
        Assert.Equal("failure-39", JObject.Parse(current[^1])["Message"]);
        Assert.All(Directory.GetFiles(logs), path => Assert.InRange(new FileInfo(path).Length, 1, 600));
        var blocked = Path.Combine(library.Root, "blocked"); await File.WriteAllTextAsync(blocked, "file");
        new DiagnosticLog(blocked).Write("preview", null, new IOException("ignored"));
    }

    private sealed class RecordingMedia : MetadataExtractionService
    {
        public List<string> Paths { get; } = [];
        public override Task<MediaMetadata> ExtractMetadataWithProbeAsync(string path, bool isVideo, CancellationToken token = default)
        {
            Paths.Add(path);
            return base.ExtractMetadataWithProbeAsync(path, isVideo, token);
        }
    }
}
