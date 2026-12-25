using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using SideHos.Core.Models;

namespace SideHos.Core.Proxy;

/// <summary>Owns active stream sessions and their unguessable proxy tokens.</summary>
public sealed class StreamSessionRegistry
{
    private readonly ConcurrentDictionary<string, StreamSession> _sessions = new(StringComparer.Ordinal);

    public int Count => _sessions.Count;

    public StreamSession Create(NormalizedVideoRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var headers = BuildUpstreamHeaders(request);
        var session = new StreamSession
        {
            Token = token,
            Request = request,
            UpstreamHeaders = headers,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        if (!_sessions.TryAdd(token, session))
        {
            throw new InvalidOperationException("Could not allocate a unique stream token.");
        }

        return session;
    }

    public bool TryGet(string token, [NotNullWhen(true)] out StreamSession? session)
    {
        if (string.IsNullOrEmpty(token))
        {
            session = null;
            return false;
        }

        return _sessions.TryGetValue(token, out session);
    }

    public bool Remove(string token) => _sessions.TryRemove(token, out _);

    public static IReadOnlyDictionary<string, string> BuildUpstreamHeaders(NormalizedVideoRequest request)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (name, value) in request.ExtraHeaders)
        {
            headers[name] = value;
        }

        // The dedicated fields are the authoritative values supplied by the extension.
        if (request.Referer is { } referer)
        {
            headers["Referer"] = referer.GetComponents(UriComponents.AbsoluteUri & ~UriComponents.Fragment, UriFormat.UriEscaped);
        }

        if (request.Origin is { } origin)
        {
            headers["Origin"] = origin;
        }

        if (request.Cookie is { } cookie)
        {
            headers["Cookie"] = cookie;
        }

        if (request.Authorization is { } authorization)
        {
            headers["Authorization"] = authorization;
        }

        headers["User-Agent"] = request.UserAgent;
        return headers;
    }
}
