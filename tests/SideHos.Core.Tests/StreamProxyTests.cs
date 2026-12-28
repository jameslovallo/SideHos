using System.Net;
using System.Net.Http;
using System.Text;
using SideHos.Core.Models;
using SideHos.Core.Proxy;

namespace SideHos.Core.Tests;

public sealed class StreamProxyTests
{
    private const string LocalBaseUrl = "http://127.0.0.1:47831";

    private static StreamProxy CreateProxy(StubHandler handler)
        => new(LocalBaseUrl, new HttpClient(handler, disposeHandler: false));

    private static StreamSession FullSession(string url = "https://media.example.com/live/master.m3u8?token=abc")
        => TestRequests.Session(new VideoRequestDto
        {
            Url = url,
            PageUrl = "https://www.example.com/watch/1",
            Referer = "https://www.example.com/watch/1",
            Origin = "https://www.example.com",
            UserAgent = "SideHosTest/1.0",
            Cookies = "sid=abc; theme=dark",
            Authorization = "Bearer topsecret",
            Headers = new Dictionary<string, string>
            {
                ["X-Playback-Token"] = "xyz",
            },
        });

    private static async Task<string> ReadTextAsync(ProxyResponse response)
    {
        Assert.NotNull(response.Body);
        using var reader = new StreamReader(
            response.Body!,
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: false,
            bufferSize: 1024,
            leaveOpen: true);
        return await reader.ReadToEndAsync();
    }

    private static HttpResponseMessage TextResponse(
        HttpStatusCode status,
        string? mediaType,
        string body,
        params (string Name, string Value)[] headers)
    {
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
        if (!string.IsNullOrEmpty(mediaType))
        {
            content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(mediaType);
        }

        var response = new HttpResponseMessage(status) { Content = content };
        foreach (var (name, value) in headers)
        {
            if (!response.Headers.TryAddWithoutValidation(name, value))
            {
                response.Content.Headers.TryAddWithoutValidation(name, value);
            }
        }

        return response;
    }

    private static HttpResponseMessage Redirect(HttpStatusCode status, string location)
    {
        var response = new HttpResponseMessage(status) { Content = new ByteArrayContent([]) };
        response.Headers.TryAddWithoutValidation("Location", location);
        return response;
    }

    private static string ProxyUrl(StreamSession session, string targetUrl)
        => $"{LocalBaseUrl}/proxy/{session.Token}/{targetUrl}";

    [Fact]
    public async Task Fetch_HlsPlaylist_RewritesAndForwardsHeaders()
    {
        const string playlist =
            "#EXTM3U\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=1280000\n" +
            "720p/index.m3u8\n" +
            "#EXT-X-KEY:METHOD=AES-128,URI=\"keys/key.bin\"\n" +
            "#EXTINF:4.0,\n" +
            "seg-1.ts\n";
        var handler = new StubHandler(_ => TextResponse(
            HttpStatusCode.OK,
            "application/vnd.apple.mpegurl",
            playlist));
        using var proxy = CreateProxy(handler);
        var session = FullSession();

        using var response = await proxy.FetchAsync(session, session.Url, null, HttpMethod.Get, CancellationToken.None);
        var body = await ReadTextAsync(response);

        Assert.Equal(200, response.StatusCode);
        Assert.Equal("application/vnd.apple.mpegurl; charset=utf-8", response.ContentType);
        Assert.Equal(Encoding.UTF8.GetByteCount(body), response.ContentLength);
        Assert.Equal("no-store, no-cache, must-revalidate", response.Headers["Cache-Control"]);

        Assert.Contains(ProxyUrl(session, "https://media.example.com/live/720p/index.m3u8"), body);
        Assert.Contains(ProxyUrl(session, "https://media.example.com/live/keys/key.bin"), body);
        Assert.Contains(ProxyUrl(session, "https://media.example.com/live/seg-1.ts"), body);
        Assert.DoesNotContain("\n720p/index.m3u8", body);

        var upstream = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, upstream.Method);
        Assert.Equal("sid=abc; theme=dark", upstream.Header("Cookie"));
        Assert.Equal("Bearer topsecret", upstream.Header("Authorization"));
        Assert.Equal("https://www.example.com/watch/1", upstream.Header("Referer"));
        Assert.Equal("https://www.example.com", upstream.Header("Origin"));
        Assert.Equal("SideHosTest/1.0", upstream.Header("User-Agent"));
        Assert.Equal("xyz", upstream.Header("X-Playback-Token"));
        Assert.Equal("*/*", upstream.Header("Accept"));
        Assert.Null(upstream.Header("Range"));
    }

    [Fact]
    public async Task Fetch_HlsDetectedByContentType_WithoutM3u8Extension()
    {
        const string playlist = "#EXTM3U\n#EXTINF:4,\nseg.ts\n";
        var handler = new StubHandler(_ => TextResponse(HttpStatusCode.OK, "application/x-mpegurl", playlist));
        using var proxy = CreateProxy(handler);
        var session = TestRequests.Session(new VideoRequestDto
        {
            Url = "https://media.example.com/play?format=hls&token=abc",
        });

        using var response = await proxy.FetchAsync(session, session.Url, null, HttpMethod.Get, CancellationToken.None);
        var body = await ReadTextAsync(response);

        Assert.Equal(200, response.StatusCode);
        Assert.Equal("application/vnd.apple.mpegurl; charset=utf-8", response.ContentType);
        Assert.Contains(ProxyUrl(session, "https://media.example.com/seg.ts"), body);
    }

    [Fact]
    public async Task Fetch_HlsDetectedByExtension_EvenWithGenericContentType()
    {
        const string playlist = "#EXTM3U\n#EXTINF:4,\nseg.ts\n";
        var handler = new StubHandler(_ => TextResponse(HttpStatusCode.OK, "application/octet-stream", playlist));
        using var proxy = CreateProxy(handler);
        var session = TestRequests.Session(new VideoRequestDto
        {
            Url = "https://media.example.com/live/master.m3u8",
        });

        using var response = await proxy.FetchAsync(session, session.Url, null, HttpMethod.Get, CancellationToken.None);
        var body = await ReadTextAsync(response);

        Assert.Equal("application/vnd.apple.mpegurl; charset=utf-8", response.ContentType);
        Assert.Contains(ProxyUrl(session, "https://media.example.com/live/seg.ts"), body);
    }

    [Fact]
    public async Task Fetch_MouflonHlsPlaylist_DecryptsSegmentsAndDropsNonStandardTags()
    {
        var playlist = string.Join("\n",
        [
            "#EXTM3U",
            "#EXT-X-VERSION:6",
            "#EXT-X-MOUFLON:PSCH:v2:Fq6m2TO2ZeBkRPm9",
            "#EXT-X-TARGETDURATION:2",
            "#EXT-X-MAP:URI=\"https://media-hls.doppiocdn.net/b-hls-28/296988889/296988889_init_OftM92sVyYFsLlVs.mp4\"",
            "#EXTINF:1.998,",
            "#EXT-X-MOUFLON:URI:https://media-hls.doppiocdn.net/b-hls-28/296988889/296988889_1028_QzMc9HgYHQ89gN5LIIBLnC_1798196809.mp4",
            "https://media-hls.doppiocdn.net/b-hls-28/media.mp4",
            "",
        ]);
        var handler = new StubHandler(_ => TextResponse(HttpStatusCode.OK, "application/vnd.apple.mpegurl", playlist));
        using var proxy = CreateProxy(handler);
        var session = TestRequests.Session(new VideoRequestDto
        {
            Url = "https://media-hls.doppiocdn.net/b-hls-28/296988889/296988889.m3u8?psch=v2&pkey=Fq6m2TO2ZeBkRPm9",
            Referer = "https://stripchat.com/itslittlelucia",
        });

        using var response = await proxy.FetchAsync(session, session.Url, null, HttpMethod.Get, CancellationToken.None);
        var body = await ReadTextAsync(response);

        Assert.Equal(200, response.StatusCode);
        Assert.Equal("application/vnd.apple.mpegurl; charset=utf-8", response.ContentType);
        Assert.DoesNotContain("MOUFLON", body);
        Assert.DoesNotContain("media.mp4", body);
        Assert.Contains(
            ProxyUrl(session, "https://media-hls.doppiocdn.net/b-hls-28/296988889/296988889_1028_iGSRniroz3jU7UjD_1798196809.mp4"),
            body);
        Assert.Contains(
            ProxyUrl(session, "https://media-hls.doppiocdn.net/b-hls-28/296988889/296988889_init_OftM92sVyYFsLlVs.mp4"),
            body);
        Assert.Equal("https://stripchat.com/itslittlelucia", Assert.Single(handler.Requests).Header("Referer"));
    }

    [Fact]
    public async Task Fetch_HlsContentTypeButHtmlBody_ReturnsBytesUntouched()
    {
        const string html = "<html><body>not a playlist</body></html>";
        var handler = new StubHandler(_ => TextResponse(HttpStatusCode.OK, "application/vnd.apple.mpegurl", html));
        using var proxy = CreateProxy(handler);
        var session = TestRequests.Session(new VideoRequestDto
        {
            Url = "https://media.example.com/live/master.m3u8",
        });

        using var response = await proxy.FetchAsync(session, session.Url, null, HttpMethod.Get, CancellationToken.None);
        var body = await ReadTextAsync(response);

        Assert.Equal(200, response.StatusCode);
        Assert.Equal("application/vnd.apple.mpegurl", response.ContentType);
        Assert.Equal(html, body);
        Assert.False(response.Headers.ContainsKey("Cache-Control"));
    }

    [Fact]
    public async Task Fetch_DashManifest_RewritesThroughProxy()
    {
        const string manifest =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<MPD xmlns=\"urn:mpeg:dash:schema:mpd:2011\" type=\"static\">" +
            "<BaseURL>video/</BaseURL>" +
            "<Period><SegmentTemplate media=\"seg-$Number$.m4s\" initialization=\"init.mp4\"/></Period>" +
            "</MPD>";
        var handler = new StubHandler(_ => TextResponse(HttpStatusCode.OK, "application/dash+xml", manifest));
        using var proxy = CreateProxy(handler);
        var session = FullSession("https://media.example.com/dash/manifest.mpd");

        using var response = await proxy.FetchAsync(session, session.Url, null, HttpMethod.Get, CancellationToken.None);
        var body = await ReadTextAsync(response);

        Assert.Equal(200, response.StatusCode);
        Assert.Equal("application/dash+xml; charset=utf-8", response.ContentType);
        Assert.Equal(Encoding.UTF8.GetByteCount(body), response.ContentLength);
        Assert.Equal("no-store, no-cache, must-revalidate", response.Headers["Cache-Control"]);
        Assert.DoesNotContain("<?xml", body);
        Assert.Contains("http://127.0.0.1:47831/proxy/" + session.Token + "/https://media.example.com/dash/video/seg-$Number$.m4s", body);
        Assert.Contains("http://127.0.0.1:47831/proxy/" + session.Token + "/https://media.example.com/dash/video/init.mp4", body);
    }

    [Fact]
    public async Task Fetch_DashManifestInvalidXml_ReturnsBytesUntouched()
    {
        const string broken = "<MPD><unclosed>";
        var handler = new StubHandler(_ => TextResponse(HttpStatusCode.OK, "application/dash+xml", broken));
        using var proxy = CreateProxy(handler);
        var session = TestRequests.Session(new VideoRequestDto
        {
            Url = "https://media.example.com/dash/manifest.mpd",
        });

        using var response = await proxy.FetchAsync(session, session.Url, null, HttpMethod.Get, CancellationToken.None);
        var body = await ReadTextAsync(response);

        Assert.Equal(200, response.StatusCode);
        Assert.Equal("application/dash+xml", response.ContentType);
        Assert.Equal(broken, body);
    }


    [Fact]
    public async Task Fetch_MasterPlaylist_WithSidebarTarget_KeepsOnlyTheMatchingVariant()
    {
        const string playlist =
            "#EXTM3U\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=640x360\n" +
            "360p/index.m3u8\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=2500000,RESOLUTION=1280x720\n" +
            "720p/index.m3u8\n";
        var handler = new StubHandler(_ => TextResponse(
            HttpStatusCode.OK,
            "application/vnd.apple.mpegurl",
            playlist));
        using var proxy = CreateProxy(handler);
        var session = FullSession();
        session.TargetHeight = 300;

        using var response = await proxy.FetchAsync(session, session.Url, null, HttpMethod.Get, CancellationToken.None);
        var body = await ReadTextAsync(response);

        Assert.Equal(200, response.StatusCode);
        Assert.Contains(ProxyUrl(session, "https://media.example.com/live/360p/index.m3u8"), body);
        Assert.DoesNotContain("720p/index.m3u8", body);
    }

    [Fact]
    public async Task Fetch_DashManifest_WithSidebarTarget_KeepsMatchingVideoRepresentation()
    {
        const string manifest =
            "<MPD xmlns=\"urn:mpeg:dash:schema:mpd:2011\" type=\"static\"><Period>" +
            "<AdaptationSet mimeType=\"video/mp4\">" +
            "<Representation id=\"360\" bandwidth=\"800000\" height=\"360\"><BaseURL>360/</BaseURL></Representation>" +
            "<Representation id=\"720\" bandwidth=\"2500000\" height=\"720\"><BaseURL>720/</BaseURL></Representation>" +
            "</AdaptationSet></Period></MPD>";
        var handler = new StubHandler(_ => TextResponse(HttpStatusCode.OK, "application/dash+xml", manifest));
        using var proxy = CreateProxy(handler);
        var session = FullSession("https://media.example.com/dash/manifest.mpd");
        session.TargetHeight = 300;

        using var response = await proxy.FetchAsync(session, session.Url, null, HttpMethod.Get, CancellationToken.None);
        var body = await ReadTextAsync(response);

        Assert.Equal(200, response.StatusCode);
        Assert.Contains("id=\"360\"", body);
        Assert.DoesNotContain("id=\"720\"", body);
    }

    [Fact]
    public async Task Fetch_HlsAfterRedirect_RewritesRelativeUrlsAgainstFinalUri()
    {
        var playlist = "#EXTM3U\n#EXTINF:4,\nseg.ts\n";
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsoluteUri == "https://origin.example.com/start.m3u8")
            {
                return Redirect(HttpStatusCode.Found, "https://cdn2.example.com/live/master.m3u8");
            }

            return TextResponse(HttpStatusCode.OK, "application/vnd.apple.mpegurl", playlist);
        });
        using var proxy = CreateProxy(handler);
        var session = TestRequests.Session(new VideoRequestDto
        {
            Url = "https://origin.example.com/start.m3u8",
        });

        using var response = await proxy.FetchAsync(session, session.Url, null, HttpMethod.Get, CancellationToken.None);
        var body = await ReadTextAsync(response);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("https://cdn2.example.com/live/master.m3u8", handler.Requests[1].Uri.AbsoluteUri);
        Assert.Contains(ProxyUrl(session, "https://cdn2.example.com/live/seg.ts"), body);
    }

    [Fact]
    public async Task Fetch_SameHostRelativeRedirect_FollowsAndForwardsCredentials()
    {
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/start")
            {
                return Redirect(HttpStatusCode.Found, "/media/video.mp4");
            }

            return TextResponse(HttpStatusCode.OK, "video/mp4", "VIDEODATA");
        });
        using var proxy = CreateProxy(handler);
        var session = FullSession("https://www.example.com/start");

        using var response = await proxy.FetchAsync(session, session.Url, null, HttpMethod.Get, CancellationToken.None);
        var body = await ReadTextAsync(response);

        Assert.Equal(200, response.StatusCode);
        Assert.Equal("VIDEODATA", body);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("https://www.example.com/media/video.mp4", handler.Requests[1].Uri.AbsoluteUri);
        Assert.Equal("sid=abc; theme=dark", handler.Requests[1].Header("Cookie"));
        Assert.Equal("Bearer topsecret", handler.Requests[1].Header("Authorization"));
        Assert.Equal("https://www.example.com/watch/1", handler.Requests[1].Header("Referer"));
    }

    [Theory]
    [InlineData("https://example.com/start", "https://cdn.example.com/video.mp4", true)]
    [InlineData("https://www.example.com/start", "https://media.www.example.com/video.mp4", true)]
    [InlineData("https://www.example.com/start", "https://example.com/video.mp4", true)]
    [InlineData("https://www.example.com/start", "https://cdn.example.com/video.mp4", false)]
    [InlineData("https://www.example.com/start", "https://other.org/video.mp4", false)]
    [InlineData("https://www.example.com/start", "https://notexample.com/video.mp4", false)]
    [InlineData("https://example.com/start", "https://evil-example.com/video.mp4", false)]
    public async Task Fetch_Redirect_SensitiveHeadersOnlyFollowSameSiteOrSubdomain(
        string startUrl,
        string redirectUrl,
        bool expectCredentials)
    {
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsoluteUri == startUrl)
            {
                return Redirect(HttpStatusCode.Found, redirectUrl);
            }

            return TextResponse(HttpStatusCode.OK, "video/mp4", "VIDEODATA");
        });
        using var proxy = CreateProxy(handler);
        var session = FullSession(startUrl);

        using var response = await proxy.FetchAsync(session, session.Url, null, HttpMethod.Get, CancellationToken.None);
        await ReadTextAsync(response);

        Assert.Equal(200, response.StatusCode);
        Assert.Equal(2, handler.Requests.Count);
        var redirected = handler.Requests[1];
        Assert.Equal(redirectUrl, redirected.Uri.AbsoluteUri);

        Assert.Equal(expectCredentials ? "sid=abc; theme=dark" : null, redirected.Header("Cookie"));
        Assert.Equal(expectCredentials ? "Bearer topsecret" : null, redirected.Header("Authorization"));
        // Non-credential headers continue to be sent.
        Assert.Equal("SideHosTest/1.0", redirected.Header("User-Agent"));
        Assert.Equal("xyz", redirected.Header("X-Playback-Token"));
        Assert.Equal("https://www.example.com/watch/1", redirected.Header("Referer"));
    }

    [Fact]
    public async Task Fetch_TooManyRedirects_Returns502()
    {
        var handler = new StubHandler(_ => Redirect(HttpStatusCode.Found, "/next"));
        using var proxy = CreateProxy(handler);
        var session = TestRequests.Session(new VideoRequestDto { Url = "https://example.com/start" });

        using var response = await proxy.FetchAsync(session, session.Url, null, HttpMethod.Get, CancellationToken.None);
        var body = await ReadTextAsync(response);

        Assert.Equal(502, response.StatusCode);
        Assert.Contains("too many times", body);
        Assert.Equal(6, handler.Requests.Count);
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://example.com/video.mp4")]
    [InlineData("javascript:alert(1)")]
    public async Task Fetch_RedirectToUnsupportedScheme_Returns502(string location)
    {
        var handler = new StubHandler(_ => Redirect(HttpStatusCode.Found, location));
        using var proxy = CreateProxy(handler);
        var session = TestRequests.Session(new VideoRequestDto { Url = "https://example.com/start" });

        using var response = await proxy.FetchAsync(session, session.Url, null, HttpMethod.Get, CancellationToken.None);
        var body = await ReadTextAsync(response);

        Assert.Equal(502, response.StatusCode);
        Assert.Contains("unsupported address", body);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Fetch_RangeRequest_ForwardsRangeAndResponseHeaders()
    {
        var handler = new StubHandler(_ =>
        {
            var response = TextResponse(HttpStatusCode.PartialContent, "video/mp4", "0123456789");
            response.Content.Headers.TryAddWithoutValidation("Content-Range", "bytes 100-109/1000");
            response.Headers.TryAddWithoutValidation("Accept-Ranges", "bytes");
            response.Content.Headers.TryAddWithoutValidation("Last-Modified", "Wed, 21 Oct 2026 07:28:00 GMT");
            response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"abc123\"");
            return response;
        });
        using var proxy = CreateProxy(handler);
        var session = TestRequests.Session(new VideoRequestDto { Url = "https://cdn.example.com/video.mp4" });

        using var response = await proxy.FetchAsync(
            session,
            session.Url,
            "  bytes=100-199  ",
            HttpMethod.Get,
            CancellationToken.None);
        var body = await ReadTextAsync(response);

        Assert.Equal(206, response.StatusCode);
        Assert.Equal("0123456789", body);
        Assert.Equal(10, response.ContentLength);
        Assert.Equal("video/mp4", response.ContentType);
        Assert.Equal("bytes 100-109/1000", response.Headers["Content-Range"]);
        Assert.Equal("bytes", response.Headers["Accept-Ranges"]);
        Assert.Equal("Wed, 21 Oct 2026 07:28:00 GMT", response.Headers["Last-Modified"]);
        Assert.Equal("\"abc123\"", response.Headers["ETag"]);
        Assert.Equal("bytes=100-199", Assert.Single(handler.Requests).Header("Range"));
    }

    [Fact]
    public async Task Fetch_HeadRequest_SendsHeadWithoutBodyOrRange()
    {
        var handler = new StubHandler(_ =>
        {
            var response = TextResponse(HttpStatusCode.OK, "video/mp4", "");
            response.Content.Headers.ContentLength = 4321;
            response.Headers.TryAddWithoutValidation("Accept-Ranges", "bytes");
            return response;
        });
        using var proxy = CreateProxy(handler);
        var session = TestRequests.Session(new VideoRequestDto { Url = "https://cdn.example.com/movie.mp4" });

        using var response = await proxy.FetchAsync(session, session.Url, "bytes=0-10", HttpMethod.Head, CancellationToken.None);

        Assert.Equal(200, response.StatusCode);
        Assert.Equal("video/mp4", response.ContentType);
        Assert.Equal(4321, response.ContentLength);
        Assert.Equal("bytes", response.Headers["Accept-Ranges"]);
        Assert.Null(response.Body);
        var upstream = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Head, upstream.Method);
        Assert.Null(upstream.Header("Range"));
    }

    [Fact]
    public async Task Fetch_NonSuccessResponse_PassesStatusHeadersAndBodyThrough()
    {
        var handler = new StubHandler(_ => TextResponse(
            HttpStatusCode.NotFound,
            "text/plain",
            "missing upstream",
            ("Cache-Control", "max-age=60")));
        using var proxy = CreateProxy(handler);
        var session = TestRequests.Session(new VideoRequestDto { Url = "https://cdn.example.com/master.m3u8" });

        using var response = await proxy.FetchAsync(session, session.Url, null, HttpMethod.Get, CancellationToken.None);
        var body = await ReadTextAsync(response);

        Assert.Equal(404, response.StatusCode);
        Assert.Equal("missing upstream", body);
        Assert.Equal("text/plain", response.ContentType);
        Assert.Equal("max-age=60", response.Headers["Cache-Control"]);
        Assert.Equal(16, response.ContentLength);
    }

    [Fact]
    public async Task Fetch_FragmentInTarget_IsStrippedBeforeRequest()
    {
        var handler = new StubHandler(_ => TextResponse(HttpStatusCode.OK, "video/mp4", "data"));
        using var proxy = CreateProxy(handler);
        var session = TestRequests.Session(new VideoRequestDto { Url = "https://cdn.example.com/video.mp4" });
        var target = new Uri("https://cdn.example.com/video.mp4#t=12");

        using var response = await proxy.FetchAsync(session, target, null, HttpMethod.Get, CancellationToken.None);

        Assert.Equal(200, response.StatusCode);
        Assert.Equal("https://cdn.example.com/video.mp4", Assert.Single(handler.Requests).Uri.AbsoluteUri);
        Assert.Equal(string.Empty, handler.Requests[0].Uri.Fragment);
    }

    [Fact]
    public async Task Fetch_NonHttpTarget_Returns400WithoutCallingUpstream()
    {
        var handler = new StubHandler(_ => TextResponse(HttpStatusCode.OK, "video/mp4", "data"));
        using var proxy = CreateProxy(handler);
        var session = TestRequests.Session(new VideoRequestDto { Url = "https://example.com/video.mp4" });

        using var response = await proxy.FetchAsync(session, new Uri("ftp://example.com/video.mp4"), null, HttpMethod.Get, CancellationToken.None);
        var body = await ReadTextAsync(response);

        Assert.Equal(400, response.StatusCode);
        Assert.Contains("http and https", body);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Fetch_UnsupportedMethod_Returns405WithoutCallingUpstream()
    {
        var handler = new StubHandler(_ => TextResponse(HttpStatusCode.OK, "video/mp4", "data"));
        using var proxy = CreateProxy(handler);
        var session = TestRequests.Session(new VideoRequestDto { Url = "https://example.com/video.mp4" });

        using var response = await proxy.FetchAsync(session, session.Url, null, HttpMethod.Post, CancellationToken.None);
        var body = await ReadTextAsync(response);

        Assert.Equal(405, response.StatusCode);
        Assert.Contains("GET and HEAD", body);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Fetch_UpstreamHttpError_Returns502()
    {
        var handler = new StubHandler((_, _) => throw new HttpRequestException("dns failure"));
        using var proxy = CreateProxy(handler);
        var session = TestRequests.Session(new VideoRequestDto { Url = "https://example.com/video.mp4" });

        using var response = await proxy.FetchAsync(session, session.Url, null, HttpMethod.Get, CancellationToken.None);
        var body = await ReadTextAsync(response);

        Assert.Equal(502, response.StatusCode);
        Assert.Contains("could not be reached", body);
        Assert.Contains("dns failure", body);
    }

    [Fact]
    public async Task Fetch_UpstreamTimeout_Returns504()
    {
        var handler = new StubHandler((_, _) => throw new TaskCanceledException("simulated timeout"));
        using var proxy = CreateProxy(handler);
        var session = TestRequests.Session(new VideoRequestDto { Url = "https://example.com/video.mp4" });

        using var response = await proxy.FetchAsync(session, session.Url, null, HttpMethod.Get, CancellationToken.None);
        var body = await ReadTextAsync(response);

        Assert.Equal(504, response.StatusCode);
        Assert.Contains("timed out", body);
    }

    [Fact]
    public async Task Fetch_CallerCancellation_Rethrows()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var handler = new StubHandler((_, cancellationToken) => throw new OperationCanceledException(cancellationToken));
        using var proxy = CreateProxy(handler);
        var session = TestRequests.Session(new VideoRequestDto { Url = "https://example.com/video.mp4" });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            proxy.FetchAsync(session, session.Url, null, HttpMethod.Get, cts.Token));
    }

    [Fact]
    public async Task Fetch_NullArguments_Throw()
    {
        var handler = new StubHandler(_ => TextResponse(HttpStatusCode.OK, "video/mp4", "data"));
        using var proxy = CreateProxy(handler);
        var session = TestRequests.Session(new VideoRequestDto { Url = "https://example.com/video.mp4" });

        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            proxy.FetchAsync(null!, session.Url, null, HttpMethod.Get, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            proxy.FetchAsync(session, null!, null, HttpMethod.Get, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            proxy.FetchAsync(session, session.Url, null, null!, CancellationToken.None));
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
            : this((request, _) => Task.FromResult(responder(request)))
        {
        }

        public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(CapturedRequest.Capture(request));
            return await _responder(request, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed record CapturedRequest(HttpMethod Method, Uri Uri, IReadOnlyDictionary<string, string> Headers)
    {
        public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;

        public static CapturedRequest Capture(HttpRequestMessage request)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in request.Headers)
            {
                headers[header.Key] = string.Join(", ", header.Value);
            }

            if (request.Content is not null)
            {
                foreach (var header in request.Content.Headers)
                {
                    headers[header.Key] = string.Join(", ", header.Value);
                }
            }

            return new CapturedRequest(request.Method, request.RequestUri!, headers);
        }
    }
}
