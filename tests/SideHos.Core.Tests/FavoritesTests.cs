using SideHos.Core.Favorites;

namespace SideHos.Core.Tests;

public sealed class FavoritesTests
{
    [Theory]
    [InlineData("https://chaturbate.com/Some_Model/", "chaturbate", "Some_Model")]
    [InlineData("https://stripchat.com/itslittlelucia?x=1", "stripchat", "itslittlelucia")]
    [InlineData("https://www.cam4.com/modelname", "cam4", "modelname")]
    [InlineData("https://www.camsoda.com/modelname", "camsoda", "modelname")]
    [InlineData("https://bongacams.com/modelname", "bongacams", "modelname")]
    [InlineData("https://www.flirt4free.com/?model=modelname", "flirt4free", "modelname")]
    [InlineData("https://www.myfreecams.com/#ModelName", "myfreecams", "ModelName")]
    [InlineData("https://streamate.com/modelname/", "streamate", "modelname")]
    [InlineData("https://www.xlovecam.com/en/modelname/", "xlovecam", "modelname")]
    [InlineData("https://dreamcam.com/modelname", "dreamcam", "modelname")]
    [InlineData("https://live.fc2.com/12345678/", "fc2live", "12345678")]
    public void ParseRoomUrl_SupportedSites(string url, string siteId, string name)
    {
        var room = SiteResolver.ParseRoomUrl(url);

        Assert.NotNull(room);
        Assert.Equal(siteId, room!.SiteId);
        Assert.Equal(name, room.Name);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a url")]
    [InlineData("https://example.com/room")]
    [InlineData("https://live.fc2.com/notanumber/")]
    [InlineData("ftp://chaturbate.com/model")]
    public void ParseRoomUrl_RejectsInvalidOrUnsupportedInput(string url)
    {
        Assert.Null(SiteResolver.ParseRoomUrl(url));
    }

    [Fact]
    public void ParseMasterPlaylist_ReadsResolutionBandwidthAndRelativeUrls()
    {
        const string playlist =
            "#EXTM3U\n" +
            "#EXT-X-MOUFLON:PSCH:v2:Fq6m2TO2ZeBkRPm9\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=900000,RESOLUTION=1280x720\n" +
            "720-low.m3u8\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=2800000,RESOLUTION=1280x720\n" +
            "720-high.m3u8\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=4500000,RESOLUTION=1920x1080\n" +
            "https://cdn.example.com/1080.m3u8\n";

        var variants = SiteResolver.ParseMasterPlaylist(playlist, "https://cdn.example.com/live/master.m3u8");

        Assert.Equal(3, variants.Count);
        Assert.Equal("https://cdn.example.com/live/720-low.m3u8", variants[0].Url);
        Assert.Equal(720u, variants[0].Height);
        Assert.Equal(2800000ul, variants[1].Bandwidth);
        Assert.Equal(1080u, variants[2].Height);
    }

    [Fact]
    public void SelectVariant_AutoPicksHighestThenHighestBandwidth()
    {
        var variants = new List<HlsVariant>
        {
            new() { Url = "https://example.com/720-low.m3u8", Height = 720, Bandwidth = 900_000 },
            new() { Url = "https://example.com/720-high.m3u8", Height = 720, Bandwidth = 2_800_000 },
            new() { Url = "https://example.com/1080.m3u8", Height = 1080, Bandwidth = 4_500_000 },
        };

        Assert.Equal("https://example.com/1080.m3u8", SiteResolver.SelectVariant(variants, 0)!.Url);
        Assert.Equal("https://example.com/720-high.m3u8", SiteResolver.SelectVariant(variants, 720)!.Url);
        Assert.Equal("https://example.com/1080.m3u8", SiteResolver.SelectVariant(variants, 1440)!.Url);
        // Nothing is at or below 480, so the nearest height above it wins,
        // and the highest bandwidth for that height is chosen.
        Assert.Equal("https://example.com/720-high.m3u8", SiteResolver.SelectVariant(variants, 480)!.Url);
    }

    [Fact]
    public void ParseMediaPlaylist_DecryptsMouflonUriAndReadsMapAndEndList()
    {
        const string playlist =
            "#EXTM3U\n" +
            "#EXT-X-VERSION:6\n" +
            "#EXT-X-MOUFLON:PSCH:v2:Fq6m2TO2ZeBkRPm9\n" +
            "#EXT-X-TARGETDURATION:2\n" +
            "#EXT-X-MEDIA-SEQUENCE:1028\n" +
            "#EXT-X-MAP:URI=\"https://media-hls.doppiocdn.net/b-hls-28/296988889/296988889_init_OftM92sVyYFsLlVs.mp4\"\n" +
            "#EXTINF:1.998,\n" +
            "#EXT-X-MOUFLON:URI:https://media-hls.doppiocdn.net/b-hls-28/296988889/296988889_1028_QzMc9HgYHQ89gN5LIIBLnC_1798196809.mp4\n" +
            "https://media-hls.doppiocdn.net/b-hls-28/media.mp4\n" +
            "#EXTINF:1.960,\n" +
            "segment-next.ts\n";

        var media = MediaPlaylistParser.Parse(
            playlist,
            "https://media-hls.doppiocdn.net/b-hls-28/296988889/296988889.m3u8?psch=v2&pkey=Fq6m2TO2ZeBkRPm9");

        Assert.Equal(2, media.TargetDuration);
        Assert.Equal(1028ul, media.MediaSequence);
        Assert.False(media.Ended);
        Assert.False(media.Encrypted);
        Assert.Equal(
            "https://media-hls.doppiocdn.net/b-hls-28/296988889/296988889_init_OftM92sVyYFsLlVs.mp4",
            media.InitializationUrl);
        Assert.Equal(2, media.Segments.Count);
        Assert.Equal(
            "https://media-hls.doppiocdn.net/b-hls-28/296988889/296988889_1028_iGSRniroz3jU7UjD_1798196809.mp4",
            media.Segments[0].Url);
        Assert.Equal(1.998, media.Segments[0].Duration);
        Assert.Equal("https://media-hls.doppiocdn.net/b-hls-28/296988889/segment-next.ts", media.Segments[1].Url);
    }

    [Fact]
    public void ParseMediaPlaylist_DetectsEncryptionAndEndList()
    {
        const string playlist =
            "#EXTM3U\n" +
            "#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\"\n" +
            "#EXTINF:4,\n" +
            "seg.ts\n" +
            "#EXT-X-ENDLIST\n";

        var media = MediaPlaylistParser.Parse(playlist, "https://example.com/live/index.m3u8");

        Assert.True(media.Encrypted);
        Assert.True(media.Ended);
        Assert.Single(media.Segments);
    }

    [Fact]
    public void FavoritesSettingsStore_RoundTripsAndNormalizes()
    {
        var directory = Path.Combine(Path.GetTempPath(), "sidehos-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(directory, "favorites.json");
            var store = new FavoritesSettingsStore(path);
            var defaults = store.Load();
            Assert.Equal(120, defaults.PollIntervalSeconds);
            Assert.Equal(FavoritesSettings.DefaultOutputPath, defaults.OutputPath);
            Assert.Empty(defaults.Rooms);

            store.Save(new FavoritesSettings
            {
                PollIntervalSeconds = 0,
                OutputPath = "  C:\\Recordings  ",
                Rooms =
                [
                    new FavoriteRoomSettings { Url = " https://chaturbate.com/room ", Quality = 720, Enabled = true },
                    new FavoriteRoomSettings { Url = "https://chaturbate.com/room", Quality = 1080 },
                    new FavoriteRoomSettings { Url = "https://stripchat.com/room", Quality = 0, Enabled = false },
                ],
            });

            var loaded = store.Load();
            Assert.Equal(120, loaded.PollIntervalSeconds);
            Assert.Equal("C:\\Recordings", loaded.OutputPath);
            Assert.Equal(2, loaded.Rooms.Count);
            Assert.Equal("https://chaturbate.com/room", loaded.Rooms[0].Url);
            Assert.Equal(720u, loaded.Rooms[0].Quality);
            Assert.False(loaded.Rooms[1].Enabled);
            Assert.Equal(30, FavoritesSettings.NormalizePollInterval(30));
            Assert.Equal(120, FavoritesSettings.NormalizePollInterval(45));
            Assert.Equal(300, FavoritesSettings.NormalizePollInterval(300));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }
}
