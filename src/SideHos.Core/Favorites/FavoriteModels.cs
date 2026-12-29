namespace SideHos.Core.Favorites;

/// <summary>A public room on one of the sites supported by the room resolvers.</summary>
public sealed record RoomInfo
{
    public required string SiteId { get; init; }
    public required string SiteName { get; init; }
    public required string Name { get; init; }
    public required string Url { get; init; }

    public string Key => $"{SiteId}:{Name}";
}

/// <summary>One playable quality from a master playlist or a site JSON API.</summary>
public sealed record HlsVariant
{
    public required string Url { get; init; }
    public uint Width { get; init; }
    public uint Height { get; init; }
    public ulong Bandwidth { get; init; }
}

public sealed class StreamInfo
{
    public bool Online { get; init; }
    public string PlaylistUrl { get; init; } = string.Empty;
    public List<HlsVariant> Variants { get; init; } = [];
}

public readonly record struct RoomCheckResult(bool Online, uint Height)
{
    /// <summary>Master or media playlist URL for live playback in the main view.</summary>
    public string PlaybackUrl { get; init; } = string.Empty;
}

/// <summary>A favorite room as saved by the app.</summary>
public sealed record FavoriteRoomSettings
{
    public string Url { get; init; } = string.Empty;
    public uint Quality { get; init; }
    public bool Enabled { get; init; }
}

/// <summary>Favorites, recording output folder, and poll interval settings.</summary>
public sealed record FavoritesSettings
{
    public const int DefaultPollIntervalSeconds = 120;
    public const uint DefaultRecordQuality = 720;

    public int PollIntervalSeconds { get; init; } = DefaultPollIntervalSeconds;

    /// <summary>Default quality for new favorite rooms and manual stream recordings.</summary>
    public uint DefaultQuality { get; init; } = DefaultRecordQuality;
    public string OutputPath { get; init; } = string.Empty;
    public List<FavoriteRoomSettings> Rooms { get; init; } = [];

    public FavoritesSettings Normalize() => this with
    {
        PollIntervalSeconds = PollIntervalSeconds <= 0 ? DefaultPollIntervalSeconds : PollIntervalSeconds,
        DefaultQuality = NormalizeQuality(DefaultQuality),
        OutputPath = string.IsNullOrWhiteSpace(OutputPath) ? DefaultOutputPath : OutputPath.Trim(),
        Rooms = Rooms
            .Where(room => !string.IsNullOrWhiteSpace(room.Url))
            .Select(room => room with { Url = room.Url.Trim() })
            .GroupBy(room => room.Url, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList(),
    };

    public static string DefaultOutputPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
        "SideHos");

    public static int NormalizePollInterval(int seconds) => seconds switch
    {
        30 => 30,
        60 => 60,
        300 => 300,
        _ => DefaultPollIntervalSeconds,
    };

    public static uint NormalizeQuality(uint quality) => quality switch
    {
        0 => 0,
        1080 => 1080,
        720 => 720,
        480 => 480,
        _ => DefaultRecordQuality,
    };
}
