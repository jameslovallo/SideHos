using SideHos.Core.Models;
using SideHos.Core.Validation;

namespace SideHos.Core.Tests;

public sealed class VideoRequestValidatorTests
{
    [Fact]
    public void Validate_FullHlsRequest_NormalizesFields()
    {
        var result = VideoRequestValidator.Validate(new VideoRequestDto
        {
            Url = "  https://cdn.example.com/live/master.m3u8?token=abc  ",
            Kind = "file",
            Title = "  My   Show\n Episode  ",
            PageUrl = "https://www.example.com/watch/123#player",
            Referer = "https://www.example.com/watch/123?ep=4",
            Origin = "https://www.example.com/some/path",
            UserAgent = "CustomAgent/1.0",
            Cookies = "a=1;\r\nb=2",
            Authorization = "Bearer secret",
            Poster = "https://img.example.com/poster.jpg",
            DurationSeconds = 1234.5,
            IsLive = true,
            Autoplay = false,
            Headers = new Dictionary<string, string>
            {
                ["X-Playback-Token"] = "xyz",
            },
        });

        Assert.True(result.IsValid);
        var video = Assert.IsType<NormalizedVideoRequest>(result.Video);
        Assert.Equal("https://cdn.example.com/live/master.m3u8?token=abc", video.Url.AbsoluteUri);
        Assert.Equal(StreamKind.Hls, video.Kind);
        Assert.Equal("My Show Episode", video.Title);
        Assert.Equal("https://www.example.com/watch/123#player", video.PageUrl!.AbsoluteUri);
        Assert.Equal("https://www.example.com/watch/123?ep=4", video.Referer!.AbsoluteUri);
        Assert.Equal("https://www.example.com", video.Origin);
        Assert.Equal("CustomAgent/1.0", video.UserAgent);
        Assert.Equal("a=1; b=2", video.Cookie);
        Assert.Equal("Bearer secret", video.Authorization);
        Assert.Equal("https://img.example.com/poster.jpg", video.Poster!.AbsoluteUri);
        Assert.Equal(TimeSpan.FromSeconds(1234.5), video.Duration);
        Assert.True(video.IsLive);
        Assert.False(video.Autoplay);
        Assert.Equal("xyz", video.ExtraHeaders["X-Playback-Token"]);
    }

    [Fact]
    public void Validate_MinimalRequest_AppliesDefaults()
    {
        var result = VideoRequestValidator.Validate(new VideoRequestDto
        {
            Url = "https://example.com/movie.mp4",
        });

        Assert.True(result.IsValid);
        var video = result.Video!;
        Assert.Equal(StreamKind.File, video.Kind);
        Assert.Null(video.PageUrl);
        Assert.Null(video.Referer);
        Assert.Null(video.Origin);
        Assert.Null(video.Cookie);
        Assert.Null(video.Authorization);
        Assert.Null(video.Poster);
        Assert.Null(video.Duration);
        Assert.Null(video.IsLive);
        Assert.Equal(VideoRequestValidator.DefaultUserAgent, video.UserAgent);
        Assert.True(video.Autoplay);
        Assert.Equal("movie", video.Title);
        Assert.Empty(video.ExtraHeaders);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Validate_MissingUrl_IsRejected(string? url)
    {
        var result = VideoRequestValidator.Validate(new VideoRequestDto { Url = url });

        Assert.False(result.IsValid);
        Assert.Contains("URL is required", result.Error);
    }

    [Theory]
    [InlineData("blob:https://example.com/1234-5678", "blob")]
    [InlineData("data:video/mp4;base64,AAAA", "Data URLs")]
    [InlineData("ftp://example.com/video.mp4", "http")]
    [InlineData("file:///C:/video.mp4", "http")]
    [InlineData("not a url", "http")]
    [InlineData("https://", "http")]
    public void Validate_UnsupportedUrl_IsRejected(string url, string expectedFragment)
    {
        var result = VideoRequestValidator.Validate(new VideoRequestDto { Url = url });

        Assert.False(result.IsValid);
        Assert.Contains(expectedFragment, result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_NullDto_IsRejected()
    {
        var result = VideoRequestValidator.Validate(null);

        Assert.False(result.IsValid);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public void Validate_OverlongUrl_IsRejected()
    {
        var url = "https://example.com/" + new string('a', VideoRequestValidator.MaxUrlLength);

        var result = VideoRequestValidator.Validate(new VideoRequestDto { Url = url });

        Assert.False(result.IsValid);
        Assert.Contains("too long", result.Error);
    }

    [Theory]
    [InlineData("https://example.com/live/master.m3u8", "file", StreamKind.Hls)]
    [InlineData("https://example.com/live/master.m3u", "dash", StreamKind.Hls)]
    [InlineData("https://example.com/live/manifest.mpd", "file", StreamKind.Dash)]
    [InlineData("https://example.com/video.mp4", "hls", StreamKind.File)]
    [InlineData("https://example.com/stream", "hls", StreamKind.Hls)]
    [InlineData("https://example.com/stream", "dash", StreamKind.Dash)]
    [InlineData("https://example.com/stream", "file", StreamKind.File)]
    [InlineData("https://example.com/stream", "auto", StreamKind.Auto)]
    [InlineData("https://example.com/stream", null, StreamKind.Auto)]
    [InlineData("https://example.com/stream", "nonsense", StreamKind.Auto)]
    public void Validate_ResolvesKindFromExtensionAndHint(string url, string? declaredKind, StreamKind expected)
    {
        var result = VideoRequestValidator.Validate(new VideoRequestDto { Url = url, Kind = declaredKind });

        Assert.True(result.IsValid);
        Assert.Equal(expected, result.Video!.Kind);
    }

    [Fact]
    public void Validate_InvalidOptionalUrls_AreIgnored()
    {
        var result = VideoRequestValidator.Validate(new VideoRequestDto
        {
            Url = "https://example.com/video.mp4",
            PageUrl = "about:blank",
            Referer = "ftp://example.com/page",
            Origin = "javascript:alert(1)",
            Poster = "blob:https://example.com/poster",
        });

        Assert.True(result.IsValid);
        var video = result.Video!;
        Assert.Null(video.PageUrl);
        Assert.Null(video.Referer);
        Assert.Null(video.Origin);
        Assert.Null(video.Poster);
    }

    [Fact]
    public void Validate_RefererFallsBackToPageUrl()
    {
        var result = VideoRequestValidator.Validate(new VideoRequestDto
        {
            Url = "https://cdn.example.com/video.mp4",
            PageUrl = "https://example.com/watch?v=1#fragment",
        });

        Assert.Equal("https://example.com/watch?v=1#fragment", result.Video!.Referer!.AbsoluteUri);
    }

    [Theory]
    [InlineData("https://example.com/videos/My%20Clip.mp4", null, "My Clip")]
    [InlineData("https://example.com/videos/master.m3u8", null, "Video from example.com")]
    [InlineData("https://www.example.com/videos/index.m3u8", null, "Video from example.com")]
    [InlineData("https://www.example.com/videos/playlist.m3u8", null, "Video from example.com")]
    [InlineData("https://www.example.com/videos/manifest.mpd", null, "Video from example.com")]
    [InlineData("https://www.example.com/", null, "Video from example.com")]
    [InlineData("https://example.com/video.mp4", "  Explicit   Title  ", "Explicit Title")]
    public void Validate_TitleFallback(string url, string? title, string expected)
    {
        var result = VideoRequestValidator.Validate(new VideoRequestDto { Url = url, Title = title });

        Assert.Equal(expected, result.Video!.Title);
    }

    [Fact]
    public void Validate_LongTitle_IsTruncated()
    {
        var title = new string('x', 500);

        var result = VideoRequestValidator.Validate(new VideoRequestDto
        {
            Url = "https://example.com/video.mp4",
            Title = title,
        });

        Assert.Equal(VideoRequestValidator.MaxTitleLength, result.Video!.Title.Length);
    }

    [Fact]
    public void Validate_InvalidDurationOrUserAgentFallbacks()
    {
        var result = VideoRequestValidator.Validate(new VideoRequestDto
        {
            Url = "https://example.com/video.mp4",
            DurationSeconds = double.NaN,
            UserAgent = "  \r\n ",
        });

        Assert.Null(result.Video!.Duration);
        Assert.Equal(VideoRequestValidator.DefaultUserAgent, result.Video.UserAgent);
    }

    [Fact]
    public void Validate_ExtraHeaders_FiltersForbiddenAndMalformedEntries()
    {
        var headers = new Dictionary<string, string>
        {
            ["Host"] = "evil.example",
            ["Range"] = "bytes=0-1",
            ["Accept-Encoding"] = "gzip",
            ["Bad Header Name"] = "value",
            ["X-Good"] = "ok",
            ["X-Empty"] = "\r\n",
        };

        var result = VideoRequestValidator.Validate(new VideoRequestDto
        {
            Url = "https://example.com/video.mp4",
            Headers = headers,
        });

        var extras = result.Video!.ExtraHeaders;
        Assert.Single(extras);
        Assert.Equal("ok", extras["X-Good"]);
    }

    [Fact]
    public void Validate_ExtraHeaders_CappedAtMaximum()
    {
        var headers = Enumerable.Range(0, 50)
            .ToDictionary(i => $"X-Header-{i}", i => $"value-{i}");

        var result = VideoRequestValidator.Validate(new VideoRequestDto
        {
            Url = "https://example.com/video.mp4",
            Headers = headers,
        });

        Assert.Equal(VideoRequestValidator.MaxHeaderCount, result.Video!.ExtraHeaders.Count);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(-0.001, false)]
    [InlineData(double.NaN, false)]
    [InlineData(double.PositiveInfinity, false)]
    [InlineData(7 * 24 * 3600, false)]
    [InlineData(0.5, true)]
    [InlineData(3600, true)]
    [InlineData(7 * 24 * 3600 - 1, true)]
    public void Validate_DurationBounds(double seconds, bool expectedValid)
    {
        var result = VideoRequestValidator.Validate(new VideoRequestDto
        {
            Url = "https://example.com/video.mp4",
            DurationSeconds = seconds,
        });

        Assert.Equal(expectedValid, result.Video!.Duration is not null);
        if (expectedValid)
        {
            Assert.Equal(TimeSpan.FromSeconds(seconds), result.Video!.Duration);
        }
    }

    [Fact]
    public void Validate_DurationIsPreserved()
    {
        var result = VideoRequestValidator.Validate(new VideoRequestDto
        {
            Url = "https://example.com/video.mp4",
            DurationSeconds = 93.25,
        });

        Assert.Equal(TimeSpan.FromSeconds(93.25), result.Video!.Duration);
    }

    [Fact]
    public void ValidateBatch_ChecksPresenceAndLimit()
    {
        Assert.NotNull(VideoRequestValidator.ValidateBatch(null));
        Assert.NotNull(VideoRequestValidator.ValidateBatch(new AddVideosRequest()));
        Assert.NotNull(VideoRequestValidator.ValidateBatch(new AddVideosRequest { Videos = [] }));

        var single = new AddVideosRequest { Videos = [new VideoRequestDto { Url = "https://example.com/a.mp4" }] };
        Assert.Null(VideoRequestValidator.ValidateBatch(single));

        var maximum = Enumerable.Range(0, VideoRequestValidator.MaxVideosPerBatch)
            .Select(i => new VideoRequestDto { Url = $"https://example.com/{i}.mp4" })
            .ToList();
        Assert.Null(VideoRequestValidator.ValidateBatch(new AddVideosRequest { Videos = maximum }));

        maximum.Add(new VideoRequestDto { Url = "https://example.com/extra.mp4" });
        Assert.NotNull(VideoRequestValidator.ValidateBatch(new AddVideosRequest { Videos = maximum }));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   \t\r\n", null)]
    [InlineData("  hello   world  ", "hello world")]
    [InlineData("line1\r\nline2", "line1 line2")]
    [InlineData("tab\there", "tab here")]
    public void Sanitize_CollapsesControlCharactersAndWhitespace(string? input, string? expected)
    {
        Assert.Equal(expected, VideoRequestValidator.Sanitize(input, 100));
    }

    [Fact]
    public void Sanitize_TruncatesToMaximum()
    {
        Assert.Equal("abcde", VideoRequestValidator.Sanitize("abcdefgh", 5));
    }
}
