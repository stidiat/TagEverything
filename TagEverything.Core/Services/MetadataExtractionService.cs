using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ImageMagick;
using Xabe.FFmpeg;
using Xabe.FFmpeg.Downloader;

namespace TagEverything.Core.Services;

public sealed record MediaPreviewError(string Code, string Message, bool Retryable);
public sealed record MediaMetadata(string Json, IMediaInfo? VideoInfo, MediaPreviewError? Error = null);
public sealed record MediaPreview(byte[]? Thumbnail, IReadOnlyList<ulong> DHashes, MediaPreviewError? Error = null)
{
    public IReadOnlyList<PreviewImage> Images { get; init; } = [];
    public ulong PrimaryHash => DHashes.FirstOrDefault();
    public string Status => Error?.Code == "UnsupportedFormat" ? "Unsupported" : Error != null ? "Failed" : Thumbnail != null ? "Ready" : "Unsupported";
}

public class MetadataExtractionService
{
    public const string VisualAlgorithm = "dHash-64-auto-orient-v2";
    private readonly SemaphoreSlim _initialization = new(1, 1);
    private readonly string _appDirectory;
    private readonly string _cacheDirectory;
    private readonly Func<string, Task> _download;
    private Task? _downloadTask;
    private bool _initialized;

    public MetadataExtractionService() : this(AppContext.BaseDirectory,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TagEverything", "ffmpeg")) { }

    public MetadataExtractionService(string appDirectory, string cacheDirectory, Func<string, Task>? download = null)
    {
        _appDirectory = appDirectory;
        _cacheDirectory = cacheDirectory;
        _download = download ?? (path => FFmpegDownloader.GetLatestVersion(FFmpegVersion.Official, path));
    }

    public static bool HasExecutablePair(string directory) =>
        File.Exists(Path.Combine(directory, "ffmpeg.exe")) && File.Exists(Path.Combine(directory, "ffprobe.exe"));

    public async Task EnsureFFmpegInitializedAsync(CancellationToken token = default)
    {
        if (_initialized) return;
        await _initialization.WaitAsync(token);
        try
        {
            if (_initialized) return;
            var location = new[] { Path.Combine(_appDirectory, "bin"), _appDirectory, _cacheDirectory }.FirstOrDefault(HasExecutablePair);
            if (location == null)
            {
                Directory.CreateDirectory(_cacheDirectory);
                try
                {
                    // The downloader has no cancellation API. A cancelled caller leaves the shared download reusable.
                    _downloadTask ??= _download(_cacheDirectory);
                    await _downloadTask.WaitAsync(TimeSpan.FromMinutes(2), token);
                    if (!HasExecutablePair(_cacheDirectory)) throw new IOException("下载结果缺少 ffmpeg.exe 或 ffprobe.exe。");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    if (_downloadTask?.IsCompleted != false) _downloadTask = null;
                    throw new IOException("无法准备视频组件。离线时请将 ffmpeg.exe 和 ffprobe.exe 同时放入程序 bin 目录；仍可导入文件并使用系统图标。", ex);
                }
                location = _cacheDirectory;
            }
            FFmpeg.SetExecutablesPath(location);
            _initialized = true;
        }
        finally { _initialization.Release(); }
    }

    public async Task<string> ExtractMetadataAsync(string filePath, bool isVideo, CancellationToken token = default)
        => (await ExtractMetadataWithProbeAsync(filePath, isVideo, token)).Json;

    // The result belongs to this analysis only; it cannot become a stale cross-file probe cache.
    public virtual async Task<MediaMetadata> ExtractMetadataWithProbeAsync(string filePath, bool isVideo, CancellationToken token = default)
    {
        var file = new FileInfo(filePath);
        var json = JObject.FromObject(new { Size = file.Length, CreationTime = file.CreationTimeUtc, ModificationTime = file.LastWriteTimeUtc });
        MediaPreviewError? error = null;
        IMediaInfo? info = null;
        if (isVideo)
        {
            var preparingComponents = true;
            try
            {
                await EnsureFFmpegInitializedAsync(token);
                preparingComponents = false;
                info = await ProbeVideoAsync(filePath, token);
                var video = info.VideoStreams.FirstOrDefault();
                if (video != null)
                {
                    json["Duration"] = info.Duration.TotalSeconds;
                    json["Bitrate"] = video.Bitrate;
                    json["Resolution"] = $"{video.Width}x{video.Height}";
                    json["Codec"] = video.Codec;
                    json["Framerate"] = video.Framerate;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                json["Error"] = ex.Message;
                error = new(preparingComponents ? "ComponentUnavailable" : "ProbeFailed", ex.Message, true);
                DiagnosticLog.Default.Write("media-metadata", filePath, ex);
            }
        }
        return new(json.ToString(Formatting.None), info, error);
    }

    protected virtual Task<IMediaInfo> ProbeVideoAsync(string path, CancellationToken token) => FFmpeg.GetMediaInfo(path, token);

    private static ulong ComputeDHash(MagickImage image)
    {
        using var clone = image.Clone();
        clone.Resize(new MagickGeometry(9, 8) { IgnoreAspectRatio = true }, FilterType.Catrom);
        using var pixels = clone.GetPixels();
        var rgb = pixels.ToByteArray(PixelMapping.RGB) ?? throw new IOException("无法读取预览像素。");
        int Luminance(int pixel)
        {
            var offset = pixel * 3;
            return (2126 * rgb[offset] + 7152 * rgb[offset + 1] + 722 * rgb[offset + 2] + 5000) / 10000;
        }
        ulong hash = 0;
        for (var y = 0; y < 8; y++)
            for (var x = 0; x < 8; x++)
            {
                var pixel = y * 9 + x;
                hash = (hash << 1) | (Luminance(pixel) > Luminance(pixel + 1) ? 1UL : 0UL);
            }
        return hash;
    }

    public async Task<MediaPreview> ExtractPreviewAsync(string path, string extension, CancellationToken token = default,
        IMediaInfo? videoInfo = null, int videoPreviewImageCount = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(videoPreviewImageCount);
        var preparingComponents = false;
        try
        {
            if (IsImageFile(extension)) return await Task.Run(() => ReadPreview(path), token);
            if (!IsVideoFile(extension)) return new(null, []);
            preparingComponents = true;
            await EnsureFFmpegInitializedAsync(token);
            preparingComponents = false;
            var info = videoInfo ?? await ProbeVideoAsync(path, token);
            var duration = info.Duration.TotalSeconds;
            var stream = info.VideoStreams.FirstOrDefault() ?? throw new NotSupportedException("文件中没有可供预览的视频轨道。");
            var hashes = new Dictionary<long, ulong>();
            var images = new List<PreviewImage>();
            byte[]? thumbnail = null;
            var featureTimes = new[] { .1, .5, .9 }.Select(f => TimeSpan.FromSeconds(Math.Max(0, duration * f))).ToArray();
            // Merge two sorted sequences without allocating a list of all requested sample times.
            var featureIndex = 0;
            long previewIndex = 1;
            while (previewIndex <= videoPreviewImageCount || featureIndex < featureTimes.Length)
            {
                token.ThrowIfCancellationRequested();
                var previewTime = previewIndex <= videoPreviewImageCount
                    ? TimeSpan.FromSeconds(Math.Max(0, duration * (previewIndex / (videoPreviewImageCount + 1d)))) : TimeSpan.MaxValue;
                var featureTime = featureIndex < featureTimes.Length ? featureTimes[featureIndex] : TimeSpan.MaxValue;
                var time = previewTime <= featureTime ? previewTime : featureTime;
                var isPreview = time == previewTime;
                var isFeature = time == featureTime;
                var temporary = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
                try
                {
                    // FromSnippet.Snapshot probes the input again for every frame. Reuse
                    // this analysis's stream instead; conversions execute sequentially.
                    var conversion = FFmpeg.Conversions.New()
                        .AddStream(stream.SetOutputFramesCount(1).SetSeek(time))
                        .SetOutput(temporary);
                    await conversion.Start(token);
                    var frame = await Task.Run(() => ReadPreview(temporary), token);
                    if (isPreview)
                    {
                        thumbnail ??= frame.Thumbnail;
                        images.Add(new(frame.Images[0].Data, time.TotalSeconds));
                        previewIndex++;
                    }
                    if (isFeature)
                    {
                        hashes[time.Ticks] = frame.PrimaryHash;
                        featureIndex++;
                    }
                }
                finally
                {
                    try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
            return new(thumbnail, featureTimes.Select(t => hashes[t.Ticks]).ToArray()) { Images = images };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            DiagnosticLog.Default.Write("media-preview", path, ex);
            var code = preparingComponents ? "ComponentUnavailable" : ex switch
            {
                NotSupportedException => "UnsupportedFormat",
                UnauthorizedAccessException => "AccessDenied",
                IOException => "IoError",
                _ => "DecodeFailed"
            };
            return new(null, [], new(code, ex.Message, code != "UnsupportedFormat"));
        }
    }

    private static MediaPreview ReadPreview(string path)
    {
        using var input = File.OpenRead(path);
        Span<byte> header = stackalloc byte[12];
        input.ReadExactly(header);
        var format = RasterFormat(header);
        if (format == MagickFormat.Unknown) throw new NotSupportedException("文件内容不是支持的栅格图片格式。");
        input.Position = 0;
        using var image = new MagickImage(input, new MagickReadSettings { Format = format, FrameIndex = 0, FrameCount = 1 });
        image.AutoOrient();
        var hash = ComputeDHash(image);
        image.Resize(new MagickGeometry(1280, 960) { Greater = true });
        image.Strip();
        image.Quality = 80;
        var fullPreview = image.ToByteArray(MagickFormat.Jpeg);
        image.Resize(new MagickGeometry(480, 320) { Greater = true });
        return new(image.ToByteArray(MagickFormat.Jpeg), [hash]) { Images = [new(fullPreview)] };
    }

    // Restrict the decoder to the supported raster formats, even for files with misleading extensions.
    private static MagickFormat RasterFormat(ReadOnlySpan<byte> header)
    {
        if (header.StartsWith(new byte[] { 0xff, 0xd8, 0xff })) return MagickFormat.Jpeg;
        if (header.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return MagickFormat.Png;
        if (header.StartsWith("GIF87a"u8) || header.StartsWith("GIF89a"u8)) return MagickFormat.Gif;
        if (header.StartsWith("BM"u8)) return MagickFormat.Bmp;
        if (header.StartsWith("RIFF"u8) && header[8..].SequenceEqual("WEBP"u8)) return MagickFormat.WebP;
        if ((header[0] == 'I' && header[1] == 'I' && header[2] is 42 or 43 && header[3] == 0) ||
            (header[0] == 'M' && header[1] == 'M' && header[2] == 0 && header[3] is 42 or 43)) return MagickFormat.Tiff;
        return MagickFormat.Unknown;
    }

    public bool IsVideoFile(string extension) => new[] { ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".webm", ".m4v" }.Contains(extension.ToLowerInvariant());
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp", ".tif", ".tiff" };
    public static bool IsSupportedImage(string extension) => ImageExtensions.Contains(extension);
    public bool IsImageFile(string extension) => IsSupportedImage(extension);
}
