using SideHos.Core.Models;

namespace SideHos.Core.Proxy;

/// <summary>
/// Credentials and headers captured for one video. A random token ties every
/// proxied request back to this session, so the local proxy cannot be abused
/// as an open relay by web pages that do not know the token.
/// </summary>
public sealed class StreamSession
{
    public required string Token { get; init; }
    public required NormalizedVideoRequest Request { get; init; }
    public required IReadOnlyDictionary<string, string> UpstreamHeaders { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }

    public Uri Url => Request.Url;
}
