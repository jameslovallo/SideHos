namespace SideHos.Core.Models;

/// <summary>Broad category of a stream handed to SideHos.</summary>
public enum StreamKind
{
    /// <summary>Unknown; the URL extension may still tell us more.</summary>
    Auto = 0,
    Hls = 1,
    Dash = 2,
    File = 3,
}

public static class StreamKindNames
{
    public const string Auto = "auto";
    public const string Hls = "hls";
    public const string Dash = "dash";
    public const string File = "file";

    public static string ToApiString(StreamKind kind) => kind switch
    {
        StreamKind.Hls => Hls,
        StreamKind.Dash => Dash,
        StreamKind.File => File,
        _ => Auto,
    };

    public static StreamKind Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        Hls or "m3u8" or "application/vnd.apple.mpegurl" or "application/x-mpegurl" => StreamKind.Hls,
        Dash or "mpd" or "application/dash+xml" => StreamKind.Dash,
        File or "video" or "direct" or "mp4" or "webm" => StreamKind.File,
        _ => StreamKind.Auto,
    };
}
