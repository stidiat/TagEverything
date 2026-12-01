using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TagEverything.Core.Services;

public sealed record UpdateRelease(string Tag, Version Version, string FileName, Uri DownloadUrl, long Size, string Sha256)
{
    public string DisplayVersion => Version.ToString();
}

public sealed record UpdateDownloadProgress(long Received, long Total)
{
    public double Percent => Total > 0 ? Math.Clamp(100d * Received / Total, 0, 100) : 0;
}

/// <summary>Reads stable GitHub releases and downloads a verified Windows installer.</summary>
public sealed partial class ReleaseUpdateService : IDisposable
{
    public const string LatestReleaseUrl = "https://api.github.com/repos/stidiat/TagEverything/releases/latest";
    private const string RepositoryUrl = "https://github.com/stidiat/TagEverything";
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private DateTimeOffset _apiRetryAfter;
    public Version CurrentVersion { get; }

    public ReleaseUpdateService(Version currentVersion, HttpClient? http = null)
    {
        CurrentVersion = Normalize(currentVersion);
        _ownsHttp = http == null;
        _http = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    }

    public async Task<UpdateRelease?> CheckAsync(CancellationToken token = default)
    {
        if (DateTimeOffset.UtcNow >= _apiRetryAfter)
        {
            try { return await CheckApiAsync(token).ConfigureAwait(false); }
            catch (HttpRequestException ex)
            { System.Diagnostics.Trace.TraceInformation("更新 API 暂不可用，改用公开发布页面：" + ex.Message); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { System.Diagnostics.Trace.TraceInformation("更新 API 超时，改用公开发布页面。" ); }
        }
        return await CheckReleasePageAsync(token).ConfigureAwait(false);
    }

    private async Task<UpdateRelease?> CheckApiAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var request = CreateRequest(new Uri(LatestReleaseUrl));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            // Avoid repeating an API request known to be limited; the public release page
            // and release downloads have a separate availability/rate limit policy.
            _apiRetryAfter = DateTimeOffset.UtcNow.AddMinutes(5);
            throw new HttpRequestException("GitHub 暂时限制了请求，请稍后再试。");
        }
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
        var root = json.RootElement;
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean()) return null;
        var tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!TryParseVersion(tag, out var version)) throw new InvalidDataException("发布版本号无法识别。" );
        if (version <= CurrentVersion) return null;
        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString() ?? "";
            var match = InstallerName().Match(name);
            if (!match.Success || !TryParseVersion(match.Groups[1].Value, out var assetVersion) || assetVersion != version) continue;
            var expectedUrl = $"https://github.com/stidiat/TagEverything/releases/download/{Uri.EscapeDataString(tag)}/{name}";
            if (asset.GetProperty("browser_download_url").GetString() != expectedUrl)
                throw new InvalidDataException("安装包下载地址不属于指定的 GitHub 发布版本。" );
            var digest = asset.TryGetProperty("digest", out var value) ? value.GetString() : null;
            if (digest == null || !Sha256Digest().IsMatch(digest))
                throw new InvalidDataException("发布的安装包缺少有效的 SHA-256 校验值。" );
            var size = asset.GetProperty("size").GetInt64();
            if (size <= 0) throw new InvalidDataException("发布的安装包大小无效。" );
            return new UpdateRelease(tag, version, name, new Uri(expectedUrl), size, digest[7..]);
        }
        throw new InvalidDataException($"存在新版本 {version}，但尚未发布 Windows x64 安装包。" );
    }

    private async Task<UpdateRelease?> CheckReleasePageAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var request = CreateRequest(new Uri(RepositoryUrl + "/releases/latest"));
        request.Method = HttpMethod.Head;
        using var latest = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        if (latest.StatusCode == HttpStatusCode.NotFound) return null;
        latest.EnsureSuccessStatusCode();
        var page = latest.RequestMessage?.RequestUri;
        var tagPrefix = RepositoryUrl + "/releases/tag/";
        if (page == null || !page.AbsoluteUri.StartsWith(tagPrefix, StringComparison.Ordinal))
            throw new InvalidDataException("无法从 GitHub 发布页面确定最新正式版本。" );
        var tag = Uri.UnescapeDataString(page.AbsoluteUri[tagPrefix.Length..]);
        if (!TryParseVersion(tag, out var version)) throw new InvalidDataException("发布版本号无法识别。" );
        if (version <= CurrentVersion) return null;

        var assetPrefix = RepositoryUrl + "/releases/download/" + Uri.EscapeDataString(tag) + "/";
        using var assetRequest = CreateRequest(new Uri(RepositoryUrl + "/releases/expanded_assets/" + Uri.EscapeDataString(tag)));
        using var assets = await _http.SendAsync(assetRequest, timeout.Token).ConfigureAwait(false);
        assets.EnsureSuccessStatusCode();
        var html = await assets.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        string? name = null;
        foreach (Match link in AssetLink().Matches(html))
        {
            if (!Uri.TryCreate(new Uri(RepositoryUrl), WebUtility.HtmlDecode(link.Groups[1].Value), out var url) ||
                !url.AbsoluteUri.StartsWith(assetPrefix, StringComparison.Ordinal)) continue;
            var candidate = url.AbsoluteUri[assetPrefix.Length..];
            var match = InstallerName().Match(candidate);
            if (match.Success && TryParseVersion(match.Groups[1].Value, out var assetVersion) && assetVersion == version)
            { name = candidate; break; }
        }
        if (name == null) throw new InvalidDataException($"存在新版本 {version}，但尚未发布 Windows x64 安装包。" );

        using var checksumRequest = CreateRequest(new Uri(assetPrefix + "SHA256SUMS.txt"));
        using var checksum = await _http.SendAsync(checksumRequest, timeout.Token).ConfigureAwait(false);
        checksum.EnsureSuccessStatusCode();
        var sums = await checksum.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        var hashes = sums.Split('\n').Select(line => ChecksumLine().Match(line.Trim()))
            .Where(match => match.Success && match.Groups[2].Value == name).Select(match => match.Groups[1].Value).ToArray();
        if (hashes.Length != 1) throw new InvalidDataException("发布的安装包缺少唯一有效的 SHA-256 校验值。" );

        var downloadUrl = new Uri(assetPrefix + name);
        using var sizeRequest = CreateRequest(downloadUrl);
        sizeRequest.Method = HttpMethod.Head;
        using var sizeResponse = await _http.SendAsync(sizeRequest, timeout.Token).ConfigureAwait(false);
        sizeResponse.EnsureSuccessStatusCode();
        if (sizeResponse.Content.Headers.ContentLength is not > 0)
            throw new InvalidDataException("无法读取发布的安装包大小。" );
        return new UpdateRelease(tag, version, name, downloadUrl, sizeResponse.Content.Headers.ContentLength.Value, hashes[0]);
    }

    public async Task<string> DownloadAsync(UpdateRelease release, string installDirectory,
        IProgress<UpdateDownloadProgress>? progress = null, CancellationToken token = default)
    {
        // Derive all local paths from the validated version, never from an arbitrary remote path.
        var match = InstallerName().Match(release.FileName);
        if (!match.Success || !TryParseVersion(match.Groups[1].Value, out var version) || version != release.Version ||
            !Sha256Digest().IsMatch("sha256:" + release.Sha256) || release.Size <= 0 ||
            release.DownloadUrl.AbsoluteUri != $"https://github.com/stidiat/TagEverything/releases/download/{Uri.EscapeDataString(release.Tag)}/{release.FileName}")
            throw new InvalidDataException("安装包信息无效。" );
        var directory = Path.Combine(Path.GetFullPath(installDirectory), "Updates");
        Directory.CreateDirectory(directory);
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("更新目录不能是符号链接或目录联接。" );
        var destination = Path.Combine(directory, release.FileName);
        if (File.Exists(destination) && await IsValidAsync(destination, release, token).ConfigureAwait(false))
        {
            progress?.Report(new(release.Size, release.Size));
            return destination;
        }
        var partial = destination + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(30));
            using var request = CreateRequest(release.DownloadUrl);
            using var headersTimeout = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            headersTimeout.CancelAfter(TimeSpan.FromSeconds(45));
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headersTimeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long length && length != release.Size)
                throw new InvalidDataException("安装包大小与发布信息不符。" );
            await using (var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false))
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920];
                long received = 0;
                var lastReport = Environment.TickCount64;
                while (true)
                {
                    using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                    readTimeout.CancelAfter(TimeSpan.FromSeconds(45));
                    var read = await input.ReadAsync(buffer, readTimeout.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    received += read;
                    if (received > release.Size) throw new InvalidDataException("安装包大小与发布信息不符。" );
                    await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
                    if (Environment.TickCount64 - lastReport >= 200)
                    {
                        progress?.Report(new(received, release.Size));
                        lastReport = Environment.TickCount64;
                    }
                }
            }
            if (!await IsValidAsync(partial, release, timeout.Token).ConfigureAwait(false))
                throw new InvalidDataException("安装包完整性校验失败，请重新下载。" );
            File.Move(partial, destination, true);
            progress?.Report(new(release.Size, release.Size));
            return destination;
        }
        finally
        {
            try { File.Delete(partial); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { System.Diagnostics.Trace.TraceWarning("无法清理未完成的更新下载：" + ex.Message); }
        }
    }

    private static async Task<bool> IsValidAsync(string path, UpdateRelease release, CancellationToken token)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("安装包不能是符号链接。" );
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        return stream.Length == release.Size && Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false))
            .Equals(release.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    private HttpRequestMessage CreateRequest(Uri url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd($"TagEverything/{CurrentVersion}");
        return request;
    }

    public static bool TryParseVersion(string value, out Version version)
    {
        version = new Version(0, 0, 0);
        var text = value.Trim();
        if (text.StartsWith('v') || text.StartsWith('V')) text = text[1..];
        if (!VersionText().IsMatch(text) || !Version.TryParse(text, out var parsed)) return false;
        version = Normalize(parsed);
        return true;
    }

    private static Version Normalize(Version version) => version.Revision > 0
        ? new Version(version.Major, version.Minor, Math.Max(0, version.Build), version.Revision)
        : new Version(version.Major, version.Minor, Math.Max(0, version.Build));

    [GeneratedRegex(@"\ATagEverything-[Vv]([0-9]+\.[0-9]+\.[0-9]+(?:\.[0-9]+)?)-Win-x64\.exe\z", RegexOptions.IgnoreCase)]
    private static partial Regex InstallerName();
    [GeneratedRegex(@"\Asha256:[a-fA-F0-9]{64}\z")]
    private static partial Regex Sha256Digest();
    [GeneratedRegex(@"\A[0-9]+\.[0-9]+(?:\.[0-9]+){0,2}\z")]
    private static partial Regex VersionText();
    [GeneratedRegex("""\bhref\s*=\s*["']([^"']+)["']""", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex AssetLink();
    [GeneratedRegex(@"\A([a-fA-F0-9]{64})\s+\*?(.+)\z")]
    private static partial Regex ChecksumLine();
    public void Dispose() { if (_ownsHttp) _http.Dispose(); }
}
