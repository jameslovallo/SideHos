namespace SideHos.Core.Models;

/// <summary>
/// A video submitted by the Firefox extension or the in-app "Add URL" box.
/// All properties are optional so a malformed extension payload produces a
/// friendly per-video validation error instead of a deserialization failure.
/// </summary>
public sealed record VideoRequestDto
{
    public string? Url { get; init; }
    public string? Kind { get; init; }
    public string? Title { get; init; }
    public string? PageUrl { get; init; }
    public string? Referer { get; init; }
    public string? Origin { get; init; }
    public string? UserAgent { get; init; }
    public string? Cookies { get; init; }
    public string? Authorization { get; init; }
    public string? Poster { get; init; }
    public double? DurationSeconds { get; init; }
    public bool? IsLive { get; init; }
    public bool Autoplay { get; init; } = true;
    public Dictionary<string, string>? Headers { get; init; }
}

public sealed record AddVideosRequest
{
    public List<VideoRequestDto>? Videos { get; init; }
}

public static class AddVideoStatus
{
    public const string Added = "added";
    public const string Duplicate = "duplicate";
    public const string Rejected = "rejected";
}

public sealed record AddVideoResultDto
{
    public required string Url { get; init; }
    public required string Status { get; init; }
    public string? Id { get; init; }
    public string? Title { get; init; }
    public string? Error { get; init; }
}

public sealed record AddVideosResponse
{
    public int Accepted { get; init; }
    public int Duplicates { get; init; }
    public int Rejected { get; init; }
    public IReadOnlyList<AddVideoResultDto> Results { get; init; } = [];
}

public sealed record VideoInfoDto
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Url { get; init; }
    public required string Kind { get; init; }
    public string? PageUrl { get; init; }
    public bool IsPlaying { get; init; }
    public bool IsPaused { get; init; }
    public bool HasError { get; init; }
    public string? Error { get; init; }
}

/// <summary>Sidebar video surface size, used by the extension to fit stream resolutions.</summary>
public sealed record PanelSizeDto
{
    public int PanelWidthDip { get; init; }
    public int VideoHeightDip { get; init; }
    public int VideoHeightPixels { get; init; }
    public double Scale { get; init; } = 1.0;
}

public sealed record HealthDto
{
    public string App { get; init; } = "SideHos";
    public string Version { get; init; } = "1.0.0";
    public bool Ok { get; init; } = true;
    public int Port { get; init; }
}
