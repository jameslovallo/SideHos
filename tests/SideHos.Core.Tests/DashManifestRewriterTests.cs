using System.Xml;
using System.Xml.Linq;
using SideHos.Core.Proxy;

namespace SideHos.Core.Tests;

public sealed class DashManifestRewriterTests
{
    private const string ProxyPrefix = "http://127.0.0.1:47831/proxy/tok/";
    private const string ManifestBase = "https://cdn.example.com/path/";

    private static string Map(Uri uri) => ProxyPrefix + uri.AbsoluteUri;

    private static XElement Find(XDocument document, string localName, int index = 0)
        => document.Descendants().Where(e => e.Name.LocalName == localName).ElementAt(index);

    private const string SampleManifest = """
        <?xml version="1.0" encoding="UTF-8"?>
        <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static">
          <BaseURL>media/</BaseURL>
          <Period>
            <AdaptationSet mimeType="video/mp4">
              <BaseURL>video/</BaseURL>
              <Representation id="1" bandwidth="1000">
                <SegmentTemplate initialization="init-$RepresentationID$.mp4" media="seg-$Number%05d$.m4s" startNumber="1"/>
              </Representation>
              <Representation id="2" bandwidth="2000">
                <BaseURL>https://cdn2.example.com/hi/</BaseURL>
                <SegmentBase indexRange="0-99"><Initialization range="0-9"/></SegmentBase>
              </Representation>
            </AdaptationSet>
            <AdaptationSet mimeType="audio/mp4">
              <Representation id="a" bandwidth="128">
                <SegmentList>
                  <Initialization sourceURL="audio/init.mp4"/>
                  <SegmentURL media="audio/seg-1.m4a" index="audio/seg-1.idx"/>
                  <SegmentURL media="data:application/octet-stream;base64,AAAA"/>
                </SegmentList>
              </Representation>
            </AdaptationSet>
          </Period>
          <Location>https://edge.example.com/manifest.mpd</Location>
        </MPD>
        """;

    [Fact]
    public void Rewrite_RewritesBaseUrlsAttributesAndLocation()
    {
        var manifestUri = new Uri(ManifestBase + "manifest.mpd");

        var result = DashManifestRewriter.Rewrite(SampleManifest, manifestUri, Map);
        var document = XDocument.Parse(result);

        Assert.Null(document.Declaration);
        Assert.DoesNotContain("<?xml", result);

        var rootBase = Find(document, "BaseURL", 0).Value;
        var videoBase = Find(document, "BaseURL", 1).Value;
        var absoluteBase = Find(document, "BaseURL", 2).Value;
        Assert.Equal(ProxyPrefix + "https://cdn.example.com/path/media/", rootBase);
        Assert.Equal(ProxyPrefix + "https://cdn.example.com/path/media/video/", videoBase);
        Assert.Equal(ProxyPrefix + "https://cdn2.example.com/hi/", absoluteBase);

        var template = Find(document, "SegmentTemplate");
        Assert.Equal(
            ProxyPrefix + "https://cdn.example.com/path/media/video/init-$RepresentationID$.mp4",
            template.Attribute("initialization")!.Value);
        Assert.Equal(
            ProxyPrefix + "https://cdn.example.com/path/media/video/seg-$Number%05d$.m4s",
            template.Attribute("media")!.Value);
        Assert.Equal("1", template.Attribute("startNumber")!.Value);

        // Range attributes are byte ranges, not URLs.
        var segmentBase = Find(document, "SegmentBase");
        Assert.Equal("0-99", segmentBase.Attribute("indexRange")!.Value);
        var initialization = segmentBase.Elements().First(e => e.Name.LocalName == "Initialization");
        Assert.Equal("0-9", initialization.Attribute("range")!.Value);

        var listInitialization = Find(document, "Initialization", 1);
        Assert.Equal(
            ProxyPrefix + "https://cdn.example.com/path/media/audio/init.mp4",
            listInitialization.Attribute("sourceURL")!.Value);

        var firstSegmentUrl = Find(document, "SegmentURL", 0);
        Assert.Equal(
            ProxyPrefix + "https://cdn.example.com/path/media/audio/seg-1.m4a",
            firstSegmentUrl.Attribute("media")!.Value);
        Assert.Equal(
            ProxyPrefix + "https://cdn.example.com/path/media/audio/seg-1.idx",
            firstSegmentUrl.Attribute("index")!.Value);

        var secondSegmentUrl = Find(document, "SegmentURL", 1);
        Assert.Equal("data:application/octet-stream;base64,AAAA", secondSegmentUrl.Attribute("media")!.Value);

        Assert.Equal(
            ProxyPrefix + "https://edge.example.com/manifest.mpd",
            Find(document, "Location").Value);
    }

    [Fact]
    public void Rewrite_NestedBaseUrlsInheritHierarchy()
    {
        var manifest = """
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011">
              <BaseURL>https://a.example.com/root/</BaseURL>
              <Period>
                <BaseURL>p1/</BaseURL>
                <AdaptationSet>
                  <BaseURL>../shared/</BaseURL>
                  <Representation>
                    <SegmentTemplate media="chunk-$Number$.m4s" initialization="init.mp4"/>
                  </Representation>
                  <Representation>
                    <BaseURL>alt/</BaseURL>
                    <SegmentTemplate media="chunk-$Number$.m4s"/>
                  </Representation>
                </AdaptationSet>
              </Period>
            </MPD>
            """;

        var result = DashManifestRewriter.Rewrite(manifest, new Uri("https://origin.example.com/manifest.mpd"), Map);
        var document = XDocument.Parse(result);

        Assert.Equal(ProxyPrefix + "https://a.example.com/root/", Find(document, "BaseURL", 0).Value);
        Assert.Equal(ProxyPrefix + "https://a.example.com/root/p1/", Find(document, "BaseURL", 1).Value);
        Assert.Equal(ProxyPrefix + "https://a.example.com/root/shared/", Find(document, "BaseURL", 2).Value);
        Assert.Equal(ProxyPrefix + "https://a.example.com/root/shared/alt/", Find(document, "BaseURL", 3).Value);

        var templates = document.Descendants().Where(e => e.Name.LocalName == "SegmentTemplate").ToList();
        Assert.Equal(ProxyPrefix + "https://a.example.com/root/shared/chunk-$Number$.m4s", templates[0].Attribute("media")!.Value);
        Assert.Equal(ProxyPrefix + "https://a.example.com/root/shared/init.mp4", templates[0].Attribute("initialization")!.Value);
        Assert.Equal(ProxyPrefix + "https://a.example.com/root/shared/alt/chunk-$Number$.m4s", templates[1].Attribute("media")!.Value);
    }

    [Fact]
    public void Rewrite_BaseUrlWithoutTrailingSlash_TreatedAsFileByUriRules()
    {
        var manifest = """
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011">
              <BaseURL>https://cdn.example.com/dir/manifest.mpd</BaseURL>
              <Period><SegmentTemplate media="seg-$Number$.m4s"/></Period>
            </MPD>
            """;

        var result = DashManifestRewriter.Rewrite(manifest, new Uri("https://origin.example.com/a.mpd"), Map);
        var document = XDocument.Parse(result);

        Assert.Equal(
            ProxyPrefix + "https://cdn.example.com/dir/seg-$Number$.m4s",
            Find(document, "SegmentTemplate").Attribute("media")!.Value);
    }

    [Fact]
    public void Rewrite_NonHttpAndEmptyReferences_AreLeftUntouched()
    {
        var manifest = """
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011">
              <BaseURL>   </BaseURL>
              <Period>
                <SegmentTemplate media="" initialization="file:///C:/init.mp4"/>
                <SegmentList>
                  <SegmentURL media="#fragment"/>
                </SegmentList>
              </Period>
            </MPD>
            """;

        var result = DashManifestRewriter.Rewrite(manifest, new Uri("https://origin.example.com/a.mpd"), Map);
        var document = XDocument.Parse(result);

        Assert.Equal(string.Empty, Find(document, "BaseURL").Value);
        var template = Find(document, "SegmentTemplate");
        Assert.Equal(string.Empty, template.Attribute("media")!.Value);
        Assert.Equal("file:///C:/init.mp4", template.Attribute("initialization")!.Value);
        Assert.Equal("#fragment", Find(document, "SegmentURL").Attribute("media")!.Value);
    }

    [Fact]
    public void Rewrite_PreservesCommentsAndAttributes()
    {
        var manifest = """
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" profiles="urn:mpeg:dash:profile:isoff-on-demand:2011">
              <!-- keep me -->
              <Period id="p0" start="PT0S">
                <SegmentTemplate timescale="1000" duration="4000" media="seg-$Number$.m4s"/>
              </Period>
            </MPD>
            """;

        var result = DashManifestRewriter.Rewrite(manifest, new Uri("https://origin.example.com/dir/a.mpd"), Map);

        Assert.Contains("<!-- keep me -->", result);
        var document = XDocument.Parse(result);
        Assert.Equal("urn:mpeg:dash:profile:isoff-on-demand:2011", document.Root!.Attribute("profiles")!.Value);
        var template = Find(document, "SegmentTemplate");
        Assert.Equal("1000", template.Attribute("timescale")!.Value);
        Assert.Equal("4000", template.Attribute("duration")!.Value);
        Assert.Equal(ProxyPrefix + "https://origin.example.com/dir/seg-$Number$.m4s", template.Attribute("media")!.Value);
    }

    [Fact]
    public void Rewrite_InvalidXml_ThrowsXmlException()
    {
        Assert.Throws<XmlException>(() =>
            DashManifestRewriter.Rewrite("<MPD><unclosed>", new Uri("https://example.com/a.mpd"), Map));
    }

    [Fact]
    public void Rewrite_Bom_IsAccepted()
    {
        var manifest = "\uFEFF<MPD xmlns=\"urn:mpeg:dash:schema:mpd:2011\"><Location>https://edge.example.com/a.mpd</Location></MPD>";

        var result = DashManifestRewriter.Rewrite(manifest, new Uri("https://origin.example.com/a.mpd"), Map);

        Assert.Contains(ProxyPrefix + "https://edge.example.com/a.mpd", result);
    }


    [Fact]
    public void SelectVideoHeight_KeepsOnlyTheVideoRepresentationThatFits()
    {
        const string manifest = """
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011">
              <Period>
                <AdaptationSet mimeType="video/mp4">
                  <Representation id="360" bandwidth="800000" width="640" height="360"/>
                  <Representation id="720-low" bandwidth="1500000" width="1280" height="720"/>
                  <Representation id="720-high" bandwidth="2500000" width="1280" height="720"/>
                  <Representation id="1080" bandwidth="5000000" width="1920" height="1080"/>
                </AdaptationSet>
                <AdaptationSet mimeType="audio/mp4">
                  <Representation id="audio" bandwidth="128000"/>
                  <Representation id="audio2" bandwidth="64000"/>
                </AdaptationSet>
              </Period>
            </MPD>
            """;

        var result = DashManifestRewriter.SelectVideoHeight(manifest, 220);
        var document = XDocument.Parse(result);
        var ids = document.Descendants()
            .Where(e => e.Name.LocalName == "Representation")
            .Select(e => e.Attribute("id")!.Value)
            .ToList();

        Assert.Contains("360", ids);
        Assert.DoesNotContain("720-low", ids);
        Assert.DoesNotContain("720-high", ids);
        Assert.DoesNotContain("1080", ids);
        Assert.Contains("audio", ids);
        Assert.Contains("audio2", ids);

        var high = DashManifestRewriter.SelectVideoHeight(manifest, 720);
        var highIds = XDocument.Parse(high).Descendants()
            .Where(e => e.Name.LocalName == "Representation")
            .Select(e => e.Attribute("id")!.Value)
            .ToList();
        Assert.Contains("720-high", highIds);
        Assert.DoesNotContain("720-low", highIds);
        Assert.DoesNotContain("1080", highIds);
        Assert.DoesNotContain("360", highIds);
    }

    [Fact]
    public void SelectVideoHeight_UnchangedWhenTargetUnknownInvalidOrNoSizedVideo()
    {
        const string manifest = """
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011">
              <Period>
                <AdaptationSet contentType="video">
                  <Representation id="only" bandwidth="1000"/>
                </AdaptationSet>
              </Period>
            </MPD>
            """;
        Assert.Same(manifest, DashManifestRewriter.SelectVideoHeight(manifest, 0));
        Assert.Same(manifest, DashManifestRewriter.SelectVideoHeight(manifest, 300));
        Assert.Same("<MPD><unclosed>", DashManifestRewriter.SelectVideoHeight("<MPD><unclosed>", 300));
        Assert.Throws<ArgumentNullException>(() => DashManifestRewriter.SelectVideoHeight(null!, 300));
    }

    [Fact]
    public void Rewrite_NullArguments_Throw()
    {
        var uri = new Uri("https://example.com/a.mpd");
        const string manifest = "<MPD/>";

        Assert.Throws<ArgumentNullException>(() => DashManifestRewriter.Rewrite(null!, uri, Map));
        Assert.Throws<ArgumentNullException>(() => DashManifestRewriter.Rewrite(manifest, null!, Map));
        Assert.Throws<ArgumentNullException>(() => DashManifestRewriter.Rewrite(manifest, uri, null!));
    }
}
