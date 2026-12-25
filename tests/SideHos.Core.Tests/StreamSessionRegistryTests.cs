using SideHos.Core.Models;
using SideHos.Core.Proxy;
using SideHos.Core.Validation;

namespace SideHos.Core.Tests;

public sealed class StreamSessionRegistryTests
{
    [Fact]
    public void Create_AllocatesUniqueOpaqueTokensAndTracksSessions()
    {
        var registry = new StreamSessionRegistry();
        var request = TestRequests.Minimal("https://example.com/video.mp4");

        var sessions = Enumerable.Range(0, 20).Select(_ => registry.Create(request)).ToList();

        Assert.Equal(20, registry.Count);
        Assert.Equal(20, sessions.Select(s => s.Token).Distinct(StringComparer.Ordinal).Count());
        Assert.All(sessions, session =>
        {
            Assert.Equal(48, session.Token.Length);
            Assert.All(session.Token, ch => Assert.True(char.IsAsciiHexDigitLower(ch) || char.IsDigit(ch)));
            Assert.Same(request, session.Request);
            Assert.Equal(request.Url, session.Url);
            Assert.True(registry.TryGet(session.Token, out var found));
            Assert.Same(session, found);
        });

        var token = sessions[0].Token;
        Assert.True(registry.Remove(token));
        Assert.False(registry.Remove(token));
        Assert.Equal(19, registry.Count);
        Assert.False(registry.TryGet(token, out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("does-not-exist")]
    public void TryGet_UnknownToken_ReturnsFalse(string? token)
    {
        var registry = new StreamSessionRegistry();

        Assert.False(registry.TryGet(token!, out var session));
        Assert.Null(session);
    }

    [Fact]
    public void Create_NullRequest_Throws()
    {
        var registry = new StreamSessionRegistry();

        Assert.Throws<ArgumentNullException>(() => registry.Create(null!));
    }

    [Fact]
    public void BuildUpstreamHeaders_DedicatedFieldsOverrideExtrasAndNormalize()
    {
        var request = TestRequests.Build(new VideoRequestDto
        {
            Url = "https://cdn.example.com/video.mp4",
            PageUrl = "https://example.com/watch?v=1#fragment",
            Origin = "https://example.com/some/path",
            UserAgent = "GoodAgent/1.0",
            Cookies = "good=1",
            Authorization = "Bearer good",
            Headers = new Dictionary<string, string>
            {
                ["referer"] = "https://evil.example/",
                ["origin"] = "https://evil.example",
                ["cookie"] = "evil=1",
                ["authorization"] = "Bearer evil",
                ["user-agent"] = "EvilAgent",
                ["X-Custom"] = "keep",
            },
        });

        var headers = StreamSessionRegistry.BuildUpstreamHeaders(request);

        Assert.Equal("https://example.com/watch?v=1", headers["Referer"]);
        Assert.Equal("https://example.com", headers["Origin"]);
        Assert.Equal("good=1", headers["Cookie"]);
        Assert.Equal("Bearer good", headers["Authorization"]);
        Assert.Equal("GoodAgent/1.0", headers["User-Agent"]);
        Assert.Equal("keep", headers["X-Custom"]);
        Assert.Equal(6, headers.Count);
    }

    [Fact]
    public void BuildUpstreamHeaders_MinimalRequest_AlwaysHasUserAgent()
    {
        var request = TestRequests.Minimal("https://example.com/video.mp4");

        var headers = StreamSessionRegistry.BuildUpstreamHeaders(request);

        Assert.Single(headers);
        Assert.Equal("User-Agent", headers.Keys.Single());
        Assert.Equal(VideoRequestValidator.DefaultUserAgent, headers["User-Agent"]);
    }

    [Fact]
    public void Create_BuildsHeadersFromRequest()
    {
        var registry = new StreamSessionRegistry();
        var request = TestRequests.Build(new VideoRequestDto
        {
            Url = "https://cdn.example.com/video.mp4",
            Referer = "https://example.com/page",
            Origin = "https://example.com",
            UserAgent = "Agent/2.0",
            Cookies = "a=b",
            Authorization = "Bearer t",
            Headers = new Dictionary<string, string> { ["X-A"] = "1" },
        });

        var session = registry.Create(request);

        Assert.Equal("https://example.com/page", session.UpstreamHeaders["Referer"]);
        Assert.Equal("https://example.com", session.UpstreamHeaders["Origin"]);
        Assert.Equal("a=b", session.UpstreamHeaders["Cookie"]);
        Assert.Equal("Bearer t", session.UpstreamHeaders["Authorization"]);
        Assert.Equal("Agent/2.0", session.UpstreamHeaders["User-Agent"]);
        Assert.Equal("1", session.UpstreamHeaders["X-A"]);
    }
}
