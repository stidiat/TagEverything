using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TagEverything.Core.Services;

namespace TagEverything.Tests;

public sealed class ReleaseUpdateTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TagEverything-update-test-" + Guid.NewGuid().ToString("N"));
    private static readonly byte[] Payload = Encoding.UTF8.GetBytes("test installer content");
    private static readonly string Digest = Convert.ToHexString(SHA256.HashData(Payload)).ToLowerInvariant();

    [Theory]
    [InlineData("V1.10.0", "1.10.0")]
    [InlineData("v1.2.5", "1.2.5")]
    [InlineData("1.2", "1.2.0")]
    [InlineData("1.2.5.0", "1.2.5")]
    [InlineData("1.2.5.1", "1.2.5.1")]
    public void ParsesAndNormalizesReleaseVersions(string tag, string expected)
    {
        Assert.True(ReleaseUpdateService.TryParseVersion(tag, out var version));
        Assert.Equal(expected, version.ToString());
    }

    [Theory]
    [InlineData("v1.3.0-beta")]
    [InlineData("../1.3.0")]
    [InlineData("unreleased")]
    public void RejectsNonStableOrInvalidVersions(string tag) => Assert.False(ReleaseUpdateService.TryParseVersion(tag, out _));

    [Theory]
    [InlineData("1.2.5.0", "1.2.5", false)]
    [InlineData("1.2.5", "1.2.4", false)]
    [InlineData("1.2.5", "1.10.0", true)]
    public async Task ComparesVersionsNumerically(string current, string latest, bool available)
    {
        using var http = Client(_ => Json(ReleaseJson(latest)));
        using var service = new ReleaseUpdateService(Version.Parse(current), http);
        Assert.Equal(available, await service.CheckAsync() != null);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task IgnoresDraftsAndPrereleases(bool draft, bool prerelease)
    {
        using var http = Client(_ => Json(ReleaseJson(draft: draft, prerelease: prerelease)));
        using var service = new ReleaseUpdateService(new(1, 0, 0), http);
        Assert.Null(await service.CheckAsync());
    }

    [Fact]
    public async Task NoPublishedReleaseIsNotAnError()
    {
        using var http = Client(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var service = new ReleaseUpdateService(new(1, 0, 0), http);
        Assert.Null(await service.CheckAsync());
    }

    [Theory]
    [InlineData("TagEverything-V1.3.0-Win-arm64.exe", null, "sha256:valid")]
    [InlineData("TagEverything-V1.2.0-Win-x64.exe", null, "sha256:valid")]
    [InlineData("TagEverything-V1.3.0-Win-x64.exe", "https://example.com/setup.exe", "sha256:valid")]
    [InlineData("TagEverything-V1.3.0-Win-x64.exe", null, null)]
    [InlineData("TagEverything-V1.3.0-Win-x64.exe", null, "sha256:invalid")]
    public async Task RejectsWrongAssetsAddressesAndMissingDigests(string name, string? url, string? digest)
    {
        using var http = Client(_ => Json(ReleaseJson(name: name, url: url, digest: digest == "sha256:valid" ? "sha256:" + Digest : digest)));
        using var service = new ReleaseUpdateService(new(1, 0, 0), http);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.CheckAsync());
    }

    [Fact]
    public async Task DownloadVerifiesAndReusesCachedInstallerInsideInstallDirectory()
    {
        var downloads = 0;
        using var http = Client(request =>
        {
            Assert.NotNull(request.Headers.UserAgent.FirstOrDefault());
            if (request.RequestUri!.Host == "api.github.com") return Json(ReleaseJson(digest: "sha256:" + Digest));
            downloads++;
            return Bytes(Payload);
        });
        using var service = new ReleaseUpdateService(new(1, 0, 0), http);
        var release = (await service.CheckAsync())!;
        var path = await service.DownloadAsync(release, _root);
        Assert.Equal(Path.Combine(_root, "Updates", release.FileName), path);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(path));
        Assert.Equal(path, await service.DownloadAsync(release, _root));
        Assert.Equal(1, downloads);
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "Updates"), "*.partial"));
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("length")]
    [InlineData("http")]
    public async Task DownloadFailuresNeverProduceExecutableAndRemovePartialFiles(string failure)
    {
        using var http = Client(request => request.RequestUri!.Host == "api.github.com"
            ? Json(ReleaseJson(digest: "sha256:" + Digest))
            : failure == "http" ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : Bytes(failure == "hash" ? Enumerable.Repeat((byte)0, Payload.Length).ToArray() : [1]));
        using var service = new ReleaseUpdateService(new(1, 0, 0), http);
        var release = (await service.CheckAsync())!;
        await Assert.ThrowsAnyAsync<Exception>(() => service.DownloadAsync(release, _root));
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "Updates")));
    }

    [Fact]
    public async Task CancellationDuringTransferRemovesPartialFile()
    {
        using var stop = new CancellationTokenSource();
        using var http = Client(request => request.RequestUri!.Host == "api.github.com"
            ? Json(ReleaseJson(digest: "sha256:" + Digest))
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new CancelingStream(stop)) });
        using var service = new ReleaseUpdateService(new(1, 0, 0), http);
        var release = (await service.CheckAsync())!;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.DownloadAsync(release, _root, token: stop.Token));
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "Updates")));
    }

    [Fact]
    public async Task ReplacesCorruptCachedInstallerAfterVerification()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Updates"));
        using var http = Client(request => request.RequestUri!.Host == "api.github.com"
            ? Json(ReleaseJson(digest: "sha256:" + Digest)) : Bytes(Payload));
        using var service = new ReleaseUpdateService(new(1, 0, 0), http);
        var release = (await service.CheckAsync())!;
        var path = Path.Combine(_root, "Updates", release.FileName);
        await File.WriteAllBytesAsync(path, [0]);
        await service.DownloadAsync(release, _root);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(path));
    }

    private static string ReleaseJson(string version = "1.3.0", string? name = null, string? url = null,
        string? digest = "sha256:placeholder", bool draft = false, bool prerelease = false)
    {
        name ??= $"TagEverything-V{version}-Win-x64.exe";
        return JsonSerializer.Serialize(new
        {
            tag_name = "V" + version, draft, prerelease,
            assets = new[] { new { name, browser_download_url = url ?? $"https://github.com/stidiat/TagEverything/releases/download/V{version}/{name}",
                size = Payload.Length, digest = digest == "sha256:placeholder" ? "sha256:" + Digest : digest } }
        });
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    private static HttpResponseMessage Bytes(byte[] data) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
    private static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> handler) => new(new Handler(handler));
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(handler(request));
    }
    private sealed class CancelingStream(CancellationTokenSource stop) : MemoryStream
    {
        public override long Length => Payload.Length;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            buffer.Span[0] = 1;
            stop.Cancel();
            return ValueTask.FromResult(1);
        }
    }
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
