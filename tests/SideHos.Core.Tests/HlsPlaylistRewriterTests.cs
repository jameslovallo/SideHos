using SideHos.Core.Proxy;

namespace SideHos.Core.Tests;

public sealed class HlsPlaylistRewriterTests
{
    private const string ProxyPrefix = "http://127.0.0.1:47831/proxy/tok/";

    private static string Map(Uri uri) => ProxyPrefix + uri.AbsoluteUri;

    [Fact]
    public void Rewrite_MasterPlaylist_RewritesLinesAndUriAttributes()
    {
        var playlist = string.Join("\r\n",
        [
            "\uFEFF#EXTM3U",
            "#EXT-X-VERSION:3",
            "#EXT-X-KEY:METHOD=AES-128,URI=\"keys/key.bin\",IV=0x1",
            "#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"a\",NAME=\"English\",URI=\"audio/en.m3u8\"",
            "#EXTINF:10.0,",
            "seg-1.ts",
            "#EXTINF:10.0,",
            "/abs/path/seg-2.ts?x=1",
            "#EXT-X-MAP:URI=\"https://other.example.com/init.mp4\"",
            "",
            "#EXT-X-KEY:METHOD=SAMPLE-AES,URI=\"data:text/plain;base64,AAAA\"",
            "#EXTINF:10.0,",
            "//cdn2.example.com/proto.ts",
            "",
        ]);
        var baseUri = new Uri("https://cdn.example.com/live/master.m3u8?token=abc");

        var result = HlsPlaylistRewriter.Rewrite(playlist, baseUri, Map);

        var expected = string.Join("\r\n",
        [
            "#EXTM3U",
            "#EXT-X-VERSION:3",
            $"#EXT-X-KEY:METHOD=AES-128,URI=\"{ProxyPrefix}https://cdn.example.com/live/keys/key.bin\",IV=0x1",
            $"#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"a\",NAME=\"English\",URI=\"{ProxyPrefix}https://cdn.example.com/live/audio/en.m3u8\"",
            "#EXTINF:10.0,",
            $"{ProxyPrefix}https://cdn.example.com/live/seg-1.ts",
            "#EXTINF:10.0,",
            $"{ProxyPrefix}https://cdn.example.com/abs/path/seg-2.ts?x=1",
            $"#EXT-X-MAP:URI=\"{ProxyPrefix}https://other.example.com/init.mp4\"",
            "",
            "#EXT-X-KEY:METHOD=SAMPLE-AES,URI=\"data:text/plain;base64,AAAA\"",
            "#EXTINF:10.0,",
            $"{ProxyPrefix}https://cdn2.example.com/proto.ts",
            "",
        ]);

        Assert.Equal(expected, result);
        Assert.DoesNotContain('\uFEFF', result);
        Assert.DoesNotContain("\n", result.Replace("\r\n", string.Empty, StringComparison.Ordinal));
    }

    [Fact]
    public void Rewrite_MediaPlaylist_PreservesLfAndTrailingNewline()
    {
        var playlist = "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6.0,\nchunk.ts\n#EXT-X-ENDLIST\n";
        var baseUri = new Uri("https://media.example.com/hls/720p/playlist.m3u8");

        var result = HlsPlaylistRewriter.Rewrite(playlist, baseUri, Map);

        Assert.Equal(
            "#EXTM3U\n" +
            "#EXT-X-TARGETDURATION:6\n" +
            "#EXTINF:6.0,\n" +
            ProxyPrefix + "https://media.example.com/hls/720p/chunk.ts\n" +
            "#EXT-X-ENDLIST\n",
            result);
    }

    [Fact]
    public void Rewrite_NoTrailingNewline_DoesNotAddOne()
    {
        var playlist = "#EXTM3U\n#EXTINF:4,\nseg.ts";
        var baseUri = new Uri("https://example.com/a/b.m3u8");

        var result = HlsPlaylistRewriter.Rewrite(playlist, baseUri, Map);

        Assert.EndsWith("/proxy/tok/https://example.com/a/seg.ts", result);
        Assert.DoesNotContain("\n", result[^1..]);
    }

    [Fact]
    public void Rewrite_ResolvesDotSegmentsAndQueryOnlyReferences()
    {
        var playlist = "#EXTM3U\n../up/seg.ts\n?token=next\n./same.ts\n";
        var baseUri = new Uri("https://example.com/a/b/c.m3u8?old=1");

        var result = HlsPlaylistRewriter.Rewrite(playlist, baseUri, Map);

        Assert.Contains($"{ProxyPrefix}https://example.com/a/up/seg.ts", result);
        Assert.Contains($"{ProxyPrefix}https://example.com/a/b/c.m3u8?token=next", result);
        Assert.Contains($"{ProxyPrefix}https://example.com/a/b/same.ts", result);
    }

    [Fact]
    public void Rewrite_LeavesNonHttpSchemesAndUnresolvableLinesUntouched()
    {
        var playlist = "#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=\"skd://key-id\"\n#EXTINF:4,\nhttp://[bad\n";
        var baseUri = new Uri("https://example.com/a/b.m3u8");

        var result = HlsPlaylistRewriter.Rewrite(playlist, baseUri, Map);

        Assert.Contains("URI=\"skd://key-id\"", result);
        Assert.Contains("\nhttp://[bad", result);
    }

    [Fact]
    public void Rewrite_IndentedUriLine_IsTrimmedAndMapped()
    {
        var playlist = "#EXTM3U\n   seg.ts   \n";
        var baseUri = new Uri("https://example.com/a/b.m3u8");

        var result = HlsPlaylistRewriter.Rewrite(playlist, baseUri, Map);

        Assert.Contains($"\n{ProxyPrefix}https://example.com/a/seg.ts\n", result);
    }

    [Fact]
    public void Rewrite_EmptyUriAttribute_IsLeftAlone()
    {
        var playlist = "#EXTM3U\n#EXT-X-KEY:METHOD=NONE,URI=\"\"\n";
        var baseUri = new Uri("https://example.com/a/b.m3u8");

        var result = HlsPlaylistRewriter.Rewrite(playlist, baseUri, Map);

        Assert.Contains("URI=\"\"", result);
    }

    [Fact]
    public void Rewrite_MouflonMediaPlaylist_DecryptsSegmentUrisAndDropsNonStandardTags()
    {
        var playlist = string.Join("\n",
        [
            "#EXTM3U",
            "#EXT-X-VERSION:6",
            "#EXT-X-MOUFLON:PSCH:v2:Fq6m2TO2ZeBkRPm9",
            "#EXT-X-TARGETDURATION:2",
            "#EXT-X-MEDIA-SEQUENCE:1028",
            "#EXT-X-MAP:URI=\"https://media-hls.doppiocdn.net/b-hls-28/296988889/296988889_init_OftM92sVyYFsLlVs.mp4\"",
            "#EXTINF:1.998,",
            "#EXT-X-MOUFLON:URI:https://media-hls.doppiocdn.net/b-hls-28/296988889/296988889_1028_QzMc9HgYHQ89gN5LIIBLnC_1798196809.mp4",
            "https://media-hls.doppiocdn.net/b-hls-28/media.mp4",
            "#EXTINF:1.960,",
            "#EXT-X-MOUFLON:URI:https://media-hls.doppiocdn.net/b-hls-28/296988889/296988889_1007_QvEgubsolEeRld1LqAInlF_1798196767.mp4",
            "https://media-hls.doppiocdn.net/b-hls-28/media.mp4",
            "",
        ]);
        var baseUri = new Uri("https://media-hls.doppiocdn.net/b-hls-28/296988889/296988889.m3u8?psch=v2&pkey=Fq6m2TO2ZeBkRPm9");

        var result = HlsPlaylistRewriter.Rewrite(playlist, baseUri, Map);

        Assert.Equal(string.Join("\n",
        [
            "#EXTM3U",
            "#EXT-X-VERSION:6",
            "#EXT-X-TARGETDURATION:2",
            "#EXT-X-MEDIA-SEQUENCE:1028",
            $"#EXT-X-MAP:URI=\"{ProxyPrefix}https://media-hls.doppiocdn.net/b-hls-28/296988889/296988889_init_OftM92sVyYFsLlVs.mp4\"",
            "#EXTINF:1.998,",
            $"{ProxyPrefix}https://media-hls.doppiocdn.net/b-hls-28/296988889/296988889_1028_iGSRniroz3jU7UjD_1798196809.mp4",
            "#EXTINF:1.960,",
            $"{ProxyPrefix}https://media-hls.doppiocdn.net/b-hls-28/296988889/296988889_1007_ulZpNe24XaFYFjb4_1798196767.mp4",
            "",
        ]), result);
        Assert.DoesNotContain("MOUFLON", result);
        Assert.DoesNotContain("/media.mp4", result);
    }

    [Fact]
    public void Rewrite_MouflonFileTag_ResolvesRelativeSegmentName()
    {
        var playlist = string.Join("\n",
        [
            "#EXTM3U",
            "#EXTINF:2.0,",
            "#EXT-X-MOUFLON:FILE:EFD1X92+KRAy",
            "placeholder.mp4",
            "",
        ]);
        var baseUri = new Uri("https://media-hls.doppiocdn.net/b-hls-28/296988889/playlist.m3u8");

        var result = HlsPlaylistRewriter.Rewrite(playlist, baseUri, Map);

        Assert.Contains($"{ProxyPrefix}https://media-hls.doppiocdn.net/b-hls-28/296988889/seg-1.mp4", result);
        Assert.DoesNotContain("placeholder.mp4", result);
        Assert.DoesNotContain("MOUFLON", result);
    }

    [Fact]
    public void Rewrite_MouflonMasterPlaylist_SkipsPschTagsAndKeepsVariants()
    {
        var playlist = string.Join("\n",
        [
            "#EXTM3U",
            "#EXT-X-VERSION:6",
            "#EXT-X-MOUFLON:PSCH:v2:Fq6m2TO2ZeBkRPm9",
            "#EXT-X-MOUFLON:PSCH:v2:OLzu7QlySkG2fVRn",
            "#EXT-X-STREAM-INF:BANDWIDTH=224153,RESOLUTION=1280x720",
            "https://media-hls.doppiocdn.net/b-hls-28/296988889/296988889.m3u8?psch=v2&pkey=Fq6m2TO2ZeBkRPm9",
            "",
        ]);
        var baseUri = new Uri("https://edge-hls.doppiocdn.net/hls/296988889/master/296988889_auto.m3u8");

        var result = HlsPlaylistRewriter.Rewrite(playlist, baseUri, Map);

        Assert.DoesNotContain("MOUFLON", result);
        Assert.Contains(
            $"{ProxyPrefix}https://media-hls.doppiocdn.net/b-hls-28/296988889/296988889.m3u8?psch=v2&pkey=Fq6m2TO2ZeBkRPm9",
            result);
    }


    [Fact]
    public void SelectVariantForHeight_PicksSmallestVariantAtOrAboveTarget()
    {
        var playlist = string.Join("\n",
        [
            "#EXTM3U",
            "#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"aud\",NAME=\"English\",URI=\"audio/en.m3u8\"",
            "#EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=640x360",
            "360p/index.m3u8",
            "#EXT-X-STREAM-INF:BANDWIDTH=2500000,RESOLUTION=1280x720",
            "720p/index.m3u8",
            "#EXT-X-STREAM-INF:BANDWIDTH=5000000,RESOLUTION=1920x1080",
            "1080p/index.m3u8",
            "",
        ]);

        var result = HlsPlaylistRewriter.SelectVariantForHeight(playlist, 220);

        Assert.Contains("360p/index.m3u8", result);
        Assert.DoesNotContain("720p/index.m3u8", result);
        Assert.DoesNotContain("1080p/index.m3u8", result);
        Assert.Contains("#EXT-X-MEDIA:TYPE=AUDIO", result);
        Assert.EndsWith("\n", result);
    }

    [Fact]
    public void SelectVariantForHeight_BelowAllPicksSmallest_AboveAllPicksLargest()
    {
        var playlist = string.Join("\n",
        [
            "#EXTM3U",
            "#EXT-X-STREAM-INF:BANDWIDTH=5000000,RESOLUTION=1920x1080",
            "1080p.m3u8",
            "#EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=640x360",
            "360p.m3u8",
            "#EXT-X-STREAM-INF:BANDWIDTH=400000,RESOLUTION=426x240",
            "240p.m3u8",
            "",
        ]);

        var tiny = HlsPlaylistRewriter.SelectVariantForHeight(playlist, 100);
        Assert.Contains("240p.m3u8", tiny);
        Assert.DoesNotContain("360p.m3u8", tiny);
        Assert.DoesNotContain("1080p.m3u8", tiny);

        var huge = HlsPlaylistRewriter.SelectVariantForHeight(playlist, 2160);
        Assert.Contains("1080p.m3u8", huge);
        Assert.DoesNotContain("360p.m3u8", huge);
        Assert.DoesNotContain("240p.m3u8", huge);
    }

    [Fact]
    public void SelectVariantForHeight_SameHeight_PicksHighestBandwidth()
    {
        var playlist = string.Join("\n",
        [
            "#EXTM3U",
            "#EXT-X-STREAM-INF:BANDWIDTH=900000,RESOLUTION=1280x720",
            "720p-low.m3u8",
            "#EXT-X-STREAM-INF:BANDWIDTH=2800000,RESOLUTION=1280x720",
            "720p-high.m3u8",
            "#EXT-X-STREAM-INF:BANDWIDTH=4500000,RESOLUTION=1920x1080",
            "1080p.m3u8",
            "",
        ]);

        var result = HlsPlaylistRewriter.SelectVariantForHeight(playlist, 720);

        Assert.Contains("720p-high.m3u8", result);
        Assert.DoesNotContain("720p-low.m3u8", result);
        Assert.DoesNotContain("1080p.m3u8", result);
    }

    [Fact]
    public void SelectVariantForHeight_MediaPlaylistUnknownTargetAndMissingResolution_AreUnchanged()
    {
        const string media = "#EXTM3U\n#EXTINF:4,\nseg.ts\n";
        Assert.Same(media, HlsPlaylistRewriter.SelectVariantForHeight(media, 300));
        Assert.Same(media, HlsPlaylistRewriter.SelectVariantForHeight(media, 0));

        const string noResolution = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000\na.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=2000\nb.m3u8\n";
        Assert.Same(noResolution, HlsPlaylistRewriter.SelectVariantForHeight(noResolution, 300));
    }

    [Fact]
    public void SelectVariantForHeight_CrlfMaster_KeepsCrlfNewlines()
    {
        var playlist = string.Join("\r\n",
        [
            "#EXTM3U",
            "#EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=640x360",
            "360p/index.m3u8",
            "#EXT-X-STREAM-INF:BANDWIDTH=2500000,RESOLUTION=1280x720",
            "720p/index.m3u8",
            "",
        ]);

        var result = HlsPlaylistRewriter.SelectVariantForHeight(playlist, 220);

        Assert.Contains("360p/index.m3u8", result);
        Assert.DoesNotContain("720p/index.m3u8", result);
        Assert.DoesNotContain("\n", result.Replace("\r\n", string.Empty, StringComparison.Ordinal));
    }

    [Fact]
    public void SelectVariantForHeight_NullPlaylist_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => HlsPlaylistRewriter.SelectVariantForHeight(null!, 300));
    }

    [Fact]
    public void Rewrite_NullArguments_Throw()
    {
        var uri = new Uri("https://example.com/a.m3u8");

        Assert.Throws<ArgumentNullException>(() => HlsPlaylistRewriter.Rewrite(null!, uri, Map));
        Assert.Throws<ArgumentNullException>(() => HlsPlaylistRewriter.Rewrite("#EXTM3U", null!, Map));
        Assert.Throws<ArgumentNullException>(() => HlsPlaylistRewriter.Rewrite("#EXTM3U", uri, null!));
    }
}
