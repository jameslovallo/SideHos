namespace SideHos.Core.Proxy;

/// <summary>
/// Builds and parses local proxy URLs of the form
/// <c>http://127.0.0.1:47831/proxy/{token}/{original absolute URL}</c>.
/// Keeping the original URL as a path suffix means relative references in
/// playlists resolve back through the proxy without any extra encoding.
/// </summary>
public sealed class ProxyUrlBuilder
{
    public const string Prefix = "/proxy/";

    public ProxyUrlBuilder(string localBaseUrl)
    {
        if (!Uri.TryCreate(localBaseUrl, UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("A valid local http base URL is required.", nameof(localBaseUrl));
        }

        BaseUrl = localBaseUrl.TrimEnd('/');
    }

    public string BaseUrl { get; }

    public string Build(StreamSession session, Uri target) => Build(session.Token, target);

    public string Build(string token, Uri target)
    {
        ArgumentException.ThrowIfNullOrEmpty(token);
        ArgumentNullException.ThrowIfNull(target);

        if (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException("Only http and https URLs can be proxied.", nameof(target));
        }

        var absolute = target.GetComponents(UriComponents.AbsoluteUri & ~UriComponents.Fragment, UriFormat.UriEscaped);
        return $"{BaseUrl}{Prefix}{token}/{absolute}";
    }

    /// <summary>
    /// Parses the raw request target (path + query) received by the local server.
    /// Works on the raw target so escaped characters and embedded URLs survive intact.
    /// </summary>
    public static bool TryParseRequestTarget(string? rawTarget, out string token, out Uri targetUri)
    {
        token = string.Empty;
        targetUri = null!;

        if (string.IsNullOrEmpty(rawTarget) || !rawTarget.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var tokenStart = Prefix.Length;
        var tokenEnd = rawTarget.IndexOf('/', tokenStart);
        if (tokenEnd <= tokenStart)
        {
            return false;
        }

        var candidateToken = rawTarget[tokenStart..tokenEnd];
        var candidateUrl = rawTarget[(tokenEnd + 1)..];
        if (candidateUrl.Length == 0 || candidateUrl.Length > 65536)
        {
            return false;
        }

        if (!Uri.TryCreate(candidateUrl, UriKind.Absolute, out var parsed) ||
            (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrEmpty(parsed.Host))
        {
            return false;
        }

        token = candidateToken;
        targetUri = parsed;
        return true;
    }
}
