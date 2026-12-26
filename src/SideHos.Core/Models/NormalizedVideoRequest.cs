namespace SideHos.Core.Models;

/// <summary>A validated, sanitized video request ready for playback and proxying.</summary>
public sealed record NormalizedVideoRequest
{
    public required Uri Url { get; init; }
    public required StreamKind Kind { get; init; }
    public required string Title { get; init; }
    public Uri? PageUrl { get; init; }
    public Uri? Referer { get; init; }
    public string? Origin { get; init; }
    public required string UserAgent { get; init; }
    public string? Cookie { get; init; }
    public string? Authorization { get; init; }
    public required IReadOnlyDictionary<string, string> ExtraHeaders { get; init; }
    public Uri? Poster { get; init; }
    public TimeSpan? Duration { get; init; }
    public bool? IsLive { get; init; }
    public bool Autoplay { get; init; } = true;

    public string Host => Url.Host;
}
