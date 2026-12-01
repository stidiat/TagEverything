using System.Net;
using System.Text;
using TagEverything.Core.Services;

namespace TagEverything.Tests;

public sealed class ReleaseUpdateFallbackTests
{
    private const string Repository = "https://github.com/stidiat/TagEverything";
    private const string Name = "TagEverything-V1.3.0-Win-x64.exe";
    private static readonly string Hash = new('a', 64);

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task FallsBackToPublicReleasesAndReadsChecksumAndSize(HttpStatusCode apiStatus)
    {
        var requests = new List<Uri>();
        using var http = Client(request =>
        {
            requests.Add(request.RequestUri!);
            return Reply(request, apiStatus);
        });
        using var service = new ReleaseUpdateService(new(1, 2, 5), http);
        var release = Assert.IsType<UpdateRelease>(await service.CheckAsync());
        Assert.Equal(new Version(1, 3, 0), release.Version);
        Assert.Equal(Name, release.FileName);
        Assert.Equal(Hash, release.Sha256);
        Assert.Equal(12345, release.Size);
        Assert.Equal(Repository + "/releases/download/V1.3.0/" + Name, release.DownloadUrl.AbsoluteUri);
        Assert.Equal(5, requests.Count);
    }

    [Fact]
    public async Task UsesPublicReleaseRedirectWithoutDownloadingAssetsWhenAlreadyCurrent()
    {
        var count = 0;
        using var http = Client(request => { count++; return Reply(request); });
        using var service = new ReleaseUpdateService(new(1, 3, 0), http);
        Assert.Null(await service.CheckAsync());
        Assert.Equal(2, count);
    }

    [Fact]
    public async Task FallsBackWhenApiConnectionFails()
    {
        using var http = Client(request => request.RequestUri!.Host == "api.github.com"
            ? throw new HttpRequestException("API unavailable") : Reply(request));
        using var service = new ReleaseUpdateService(new(1, 2, 5), http);
        Assert.NotNull(await service.CheckAsync());
    }

    [Fact]
    public async Task AvoidsRepeatedApiRequestsAfterRateLimit()
    {
        var apiRequests = 0;
        using var http = Client(request =>
        {
            if (request.RequestUri!.Host == "api.github.com") apiRequests++;
            return Reply(request);
        });
        using var service = new ReleaseUpdateService(new(1, 2, 5), http);
        Assert.NotNull(await service.CheckAsync());
        Assert.NotNull(await service.CheckAsync());
        Assert.Equal(1, apiRequests);
    }

    [Theory]
    [InlineData("https://example.com/releases/tag/V1.3.0")]
    [InlineData("https://github.com/other/repo/releases/tag/V1.3.0")]
    [InlineData("https://github.com/stidiat/TagEverything/releases/tag/V1.3.0-beta")]
    public async Task RejectsUnexpectedLatestRedirects(string redirect)
    {
        using var http = Client(request => Reply(request, redirect: redirect));
        using var service = new ReleaseUpdateService(new(1, 2, 5), http);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.CheckAsync());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("invalid")]
    [InlineData("wrong-file")]
    [InlineData("duplicate")]
    public async Task RefusesFallbackWithoutOneMatchingChecksum(string failure)
    {
        var sums = failure switch
        {
            "invalid" => "not-a-hash  " + Name,
            "wrong-file" => Hash + "  another.exe",
            "duplicate" => Hash + "  " + Name + "\n" + Hash + "  " + Name,
            _ => ""
        };
        using var http = Client(request => Reply(request, sums: sums));
        using var service = new ReleaseUpdateService(new(1, 2, 5), http);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.CheckAsync());
    }

    [Theory]
    [InlineData("/stidiat/TagEverything/releases/download/V1.3.0/TagEverything-V1.2.0-Win-x64.exe")]
    [InlineData("https://example.com/TagEverything-V1.3.0-Win-x64.exe")]
    [InlineData("/stidiat/TagEverything/releases/download/V1.3.0/TagEverything-V1.3.0-Win-x64.exe?other=1")]
    public async Task RefusesWrongInstallerLinksInFallback(string link)
    {
        using var http = Client(request => Reply(request, assetLink: link));
        using var service = new ReleaseUpdateService(new(1, 2, 5), http);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.CheckAsync());
    }

    [Fact]
    public async Task PropagatesCallerCancellationWithoutFallback()
    {
        using var stop = new CancellationTokenSource();
        var count = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            count++;
            stop.Cancel();
            throw new OperationCanceledException(stop.Token);
        }));
        using var service = new ReleaseUpdateService(new(1, 2, 5), http);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.CheckAsync(stop.Token));
        Assert.Equal(1, count);
    }

    private static HttpResponseMessage Reply(HttpRequestMessage request, HttpStatusCode apiStatus = HttpStatusCode.Forbidden,
        string? redirect = null, string? sums = null, string? assetLink = null)
    {
        var url = request.RequestUri!;
        if (url.Host == "api.github.com") return new(apiStatus);
        if (url.AbsolutePath.EndsWith("/releases/latest"))
            return new(HttpStatusCode.OK) { RequestMessage = new(HttpMethod.Head, redirect ?? Repository + "/releases/tag/V1.3.0") };
        if (url.AbsolutePath.Contains("/expanded_assets/"))
            return Text("<a href='" + (assetLink ?? "/stidiat/TagEverything/releases/download/V1.3.0/" + Name) + "'>installer</a>");
        if (url.AbsolutePath.EndsWith("SHA256SUMS.txt")) return Text(sums ?? Hash + "  " + Name + "\r\n");
        Assert.Equal(HttpMethod.Head, request.Method);
        var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
        result.Content.Headers.ContentLength = 12345;
        return result;
    }

    private static HttpResponseMessage Text(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value, Encoding.UTF8) };
    private static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> reply) => new(new Handler(reply));
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(reply(request));
    }
}
