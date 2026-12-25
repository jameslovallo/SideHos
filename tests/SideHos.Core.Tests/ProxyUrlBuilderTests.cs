using SideHos.Core.Proxy;

namespace SideHos.Core.Tests;

public sealed class ProxyUrlBuilderTests
{
    private const string BaseUrl = "http://127.0.0.1:47831";

    [Fact]
    public void Constructor_TrimsTrailingSlash()
    {
        var builder = new ProxyUrlBuilder("http://127.0.0.1:47831/");

        Assert.Equal(BaseUrl, builder.BaseUrl);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a url")]
    [InlineData("ftp://127.0.0.1:47831")]
    [InlineData("/relative")]
    public void Constructor_InvalidBaseUrl_Throws(string baseUrl)
    {
        Assert.Throws<ArgumentException>(() => new ProxyUrlBuilder(baseUrl));
    }

    [Fact]
    public void Build_KeepsAbsoluteUrlAsPathSuffix()
    {
        var builder = new ProxyUrlBuilder(BaseUrl);
        var target = new Uri("https://cdn.example.com/live/chunk.m3u8?token=a%2Fb&x=1#frag");

        var built = builder.Build("tok123", target);

        Assert.Equal(
            "http://127.0.0.1:47831/proxy/tok123/https://cdn.example.com/live/chunk.m3u8?token=a%2Fb&x=1",
            built);
    }

    [Fact]
    public void Build_UsesSessionToken()
    {
        var builder = new ProxyUrlBuilder(BaseUrl);
        var session = new StreamSession
        {
            Token = "abc",
            Request = TestRequests.Minimal("https://example.com/video.mp4"),
            UpstreamHeaders = new Dictionary<string, string>(),
            CreatedAt = DateTimeOffset.UtcNow,
        };

        Assert.Equal(
            "http://127.0.0.1:47831/proxy/abc/https://example.com/video.mp4",
            builder.Build(session, session.Url));
    }

    [Theory]
    [InlineData("ftp://example.com/video.mp4")]
    [InlineData("file:///C:/video.mp4")]
    public void Build_NonHttpTarget_Throws(string url)
    {
        var builder = new ProxyUrlBuilder(BaseUrl);

        Assert.Throws<ArgumentException>(() => builder.Build("tok", new Uri(url)));
    }

    [Fact]
    public void Build_EmptyToken_Throws()
    {
        var builder = new ProxyUrlBuilder(BaseUrl);

        Assert.Throws<ArgumentException>(() => builder.Build("", new Uri("https://example.com/a.mp4")));
    }

    [Theory]
    [InlineData("/proxy/tok/https://cdn.example.com/live/master.m3u8", "tok", "https://cdn.example.com/live/master.m3u8")]
    [InlineData("/proxy/tok/https://cdn.example.com/a/b.ts?x=1&y=2", "tok", "https://cdn.example.com/a/b.ts?x=1&y=2")]
    [InlineData("/proxy/tok/http://example.com/video.mp4", "tok", "http://example.com/video.mp4")]
    [InlineData("/proxy/tok/https://cdn.example.com/path%20with%20spaces/file.mp4", "tok", "https://cdn.example.com/path%20with%20spaces/file.mp4")]
    public void TryParseRequestTarget_ValidTargets(string rawTarget, string expectedToken, string expectedUrl)
    {
        var ok = ProxyUrlBuilder.TryParseRequestTarget(rawTarget, out var token, out var target);

        Assert.True(ok);
        Assert.Equal(expectedToken, token);
        Assert.Equal(expectedUrl, target.AbsoluteUri);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/api/health")]
    [InlineData("/proxy/")]
    [InlineData("/proxy/tok")]
    [InlineData("/proxy/tok/")]
    [InlineData("/proxy//https://example.com/a.mp4")]
    [InlineData("/proxy/tok/ftp://example.com/a.mp4")]
    [InlineData("/proxy/tok//example.com/a.mp4")]
    [InlineData("/proxy/tok/not-a-url")]
    [InlineData("proxy/tok/https://example.com/a.mp4")]
    public void TryParseRequestTarget_InvalidTargets(string? rawTarget)
    {
        var ok = ProxyUrlBuilder.TryParseRequestTarget(rawTarget, out var token, out var target);

        Assert.False(ok);
        Assert.Equal(string.Empty, token);
        Assert.Null(target);
    }

    [Fact]
    public void TryParseRequestTarget_TooLongTarget_IsRejected()
    {
        var rawTarget = "/proxy/tok/https://example.com/" + new string('a', 65536);

        Assert.False(ProxyUrlBuilder.TryParseRequestTarget(rawTarget, out _, out _));
    }

    [Fact]
    public void BuildThenParse_RoundTripsEscapedPathAndQuery()
    {
        var builder = new ProxyUrlBuilder(BaseUrl);
        var target = new Uri("https://media.example.com/a%20b/stream.m3u8?token=a%2Fb&expires=123");

        var built = builder.Build("token-1", target);
        var local = new Uri(built);
        var rawTarget = local.GetComponents(UriComponents.PathAndQuery, UriFormat.UriEscaped);

        var ok = ProxyUrlBuilder.TryParseRequestTarget(rawTarget, out var token, out var parsed);

        Assert.True(ok);
        Assert.Equal("token-1", token);
        Assert.Equal(target.AbsoluteUri, parsed.AbsoluteUri);
    }
}
