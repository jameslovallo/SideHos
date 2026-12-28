using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml;

namespace SideHos.Core.Proxy;

/// <summary>
/// Fetches upstream media on behalf of LibVLC, attaching the cookies and headers
/// captured from Firefox. HLS and DASH manifests are rewritten so that every
/// subsequent request also flows through this proxy. The browser tab is never
/// needed again once the video has been added.
/// </summary>
public sealed class StreamProxy : IDisposable
{
    private const int MaxRedirects = 5;

    private static readonly HashSet<string> HlsContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "application/vnd.apple.mpegurl",
        "application/x-mpegurl",
        "application/mpegurl",
        "audio/mpegurl",
        "audio/x-mpegurl",
        "vnd.apple.mpegurl",
    };

    private static readonly string[] ForwardedResponseHeaders =
    [
        "Content-Range", "Accept-Ranges", "Last-Modified", "ETag",
        "Cache-Control", "Expires", "Content-Disposition", "Content-Encoding", "Content-Language",
    ];

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly ProxyUrlBuilder _urlBuilder;

    public StreamProxy(string localBaseUrl, HttpClient? httpClient = null)
    {
        _urlBuilder = new ProxyUrlBuilder(localBaseUrl);
        if (httpClient is null)
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.All,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(15),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            };
            _httpClient = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = TimeSpan.FromSeconds(45),
            };
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
    }

    public async Task<ProxyResponse> FetchAsync(
        StreamSession session,
        Uri targetUri,
        string? rangeHeader,
        HttpMethod method,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(targetUri);
        ArgumentNullException.ThrowIfNull(method);

        if (!IsHttp(targetUri))
        {
            return ProxyResponse.Text(400, "Only http and https upstream URLs can be proxied.");
        }

        if (method != HttpMethod.Get && method != HttpMethod.Head)
        {
            return ProxyResponse.Text(405, "Only GET and HEAD are supported by the stream proxy.");
        }

        var currentUri = StripFragment(targetUri);
        var currentMethod = method;

        for (var redirect = 0; redirect <= MaxRedirects; redirect++)
        {
            using var request = new HttpRequestMessage(currentMethod, currentUri);
            ApplyRequestHeaders(request, session, currentUri, rangeHeader);

            HttpResponseMessage response;
            try
            {
                response = await _httpClient
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return ProxyResponse.Text(504, "The upstream stream timed out.");
            }
            catch (HttpRequestException ex)
            {
                return ProxyResponse.Text(502, $"The upstream stream could not be reached. {ex.Message}");
            }

            if (IsRedirect(response.StatusCode) && response.Headers.Location is { } location)
            {
                if (redirect == MaxRedirects)
                {
                    response.Dispose();
                    return ProxyResponse.Text(502, "The upstream stream redirected too many times.");
                }

                if (!Uri.TryCreate(currentUri, location, out var nextUri) || !IsHttp(nextUri))
                {
                    response.Dispose();
                    return ProxyResponse.Text(502, "The upstream stream redirected to an unsupported address.");
                }

                if (response.StatusCode == HttpStatusCode.SeeOther && currentMethod != HttpMethod.Head)
                {
                    currentMethod = HttpMethod.Get;
                }

                currentUri = StripFragment(nextUri);
                response.Dispose();
                continue;
            }

            return await BuildResponseAsync(response, currentUri, currentMethod, session, cancellationToken)
                .ConfigureAwait(false);
        }

        return ProxyResponse.Text(502, "The upstream stream redirected too many times.");
    }

    private static void ApplyRequestHeaders(
        HttpRequestMessage request,
        StreamSession session,
        Uri targetUri,
        string? rangeHeader)
    {
        foreach (var (name, value) in session.UpstreamHeaders)
        {
            if (IsSensitiveHeader(name) && !IsSameSiteOrSubdomain(session.Url.Host, targetUri.Host))
            {
                continue;
            }

            request.Headers.TryAddWithoutValidation(name, value);
        }

        if (!request.Headers.Contains("Accept"))
        {
            request.Headers.TryAddWithoutValidation("Accept", "*/*");
        }

        // Range is always taken from the current client request, never from captured headers.
        if (!string.IsNullOrWhiteSpace(rangeHeader) && request.Method != HttpMethod.Head)
        {
            request.Headers.TryAddWithoutValidation("Range", rangeHeader.Trim());
        }
    }

    private async Task<ProxyResponse> BuildResponseAsync(
        HttpResponseMessage response,
        Uri requestedUri,
        HttpMethod method,
        StreamSession session,
        CancellationToken cancellationToken)
    {
        var token = session.Token;
        var status = (int)response.StatusCode;
        var finalUri = response.RequestMessage?.RequestUri ?? requestedUri;
        var originalContentType = response.Content.Headers.ContentType?.ToString();
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        var success = status is >= 200 and < 300;

        if (success && method != HttpMethod.Head && LooksLikeHls(finalUri, mediaType))
        {
            byte[] bytes;
            try
            {
                bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                response.Dispose();
            }

            var text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
            if (text.Contains("#EXTM3U", StringComparison.Ordinal))
            {
                if (session.TargetHeight > 0)
                {
                    // Pick the variant that matches the sidebar's video height
                    // instead of letting the player take the largest variant.
                    text = HlsPlaylistRewriter.SelectVariantForHeight(text, session.TargetHeight);
                }

                var rewritten = HlsPlaylistRewriter.Rewrite(text, finalUri, uri => _urlBuilder.Build(token, uri));
                return ProxyResponse.FromBytes(
                    status,
                    "application/vnd.apple.mpegurl; charset=utf-8",
                    Encoding.UTF8.GetBytes(rewritten),
                    NoCacheHeaders());
            }

            return ProxyResponse.FromBytes(status, originalContentType ?? "application/octet-stream", bytes);
        }

        if (success && method != HttpMethod.Head && LooksLikeDash(finalUri, mediaType))
        {
            byte[] bytes;
            try
            {
                bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                response.Dispose();
            }

            var text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
            try
            {
                if (session.TargetHeight > 0)
                {
                    text = DashManifestRewriter.SelectVideoHeight(text, session.TargetHeight);
                }

                var rewritten = DashManifestRewriter.Rewrite(text, finalUri, uri => _urlBuilder.Build(token, uri));
                return ProxyResponse.FromBytes(
                    status,
                    "application/dash+xml; charset=utf-8",
                    Encoding.UTF8.GetBytes(rewritten),
                    NoCacheHeaders());
            }
            catch (XmlException)
            {
                // Not a manifest after all (for example an HTML error page served with 200).
                return ProxyResponse.FromBytes(status, originalContentType ?? "application/octet-stream", bytes);
            }
        }

        var headers = CopyResponseHeaders(response);
        var contentType = response.Content.Headers.ContentType?.ToString();
        var contentLength = response.Content.Headers.ContentLength;

        if (method == HttpMethod.Head)
        {
            response.Dispose();
            return new ProxyResponse(status, contentType, contentLength, headers, body: null);
        }

        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return new ProxyResponse(status, contentType, contentLength, headers, stream, response);
    }

    private static IReadOnlyDictionary<string, string> NoCacheHeaders()
        => new Dictionary<string, string> { ["Cache-Control"] = "no-store, no-cache, must-revalidate" };

    private static IReadOnlyDictionary<string, string> CopyResponseHeaders(HttpResponseMessage response)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in ForwardedResponseHeaders)
        {
            if (response.Headers.TryGetValues(name, out var values) ||
                response.Content.Headers.TryGetValues(name, out values))
            {
                headers[name] = string.Join(", ", values);
            }
        }

        return headers;
    }

    private static bool LooksLikeHls(Uri uri, string? mediaType)
    {
        if (!string.IsNullOrEmpty(mediaType) && HlsContentTypes.Contains(mediaType))
        {
            return true;
        }

        var extension = Path.GetExtension(uri.AbsolutePath);
        return extension.Equals(".m3u8", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".m3u", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeDash(Uri uri, string? mediaType)
    {
        if (string.Equals(mediaType, "application/dash+xml", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return Path.GetExtension(uri.AbsolutePath).Equals(".mpd", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsSensitiveHeader(string name)
        => name.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Sensitive headers are only forwarded to the same host, a subdomain of it,
    /// or its parent domain. They are never leaked to an unrelated host on redirect.
    /// </summary>
    internal static bool IsSameSiteOrSubdomain(string originalHost, string targetHost)
    {
        var a = originalHost.TrimEnd('.').ToLowerInvariant();
        var b = targetHost.TrimEnd('.').ToLowerInvariant();
        if (a.Length == 0 || b.Length == 0)
        {
            return false;
        }

        if (a == b)
        {
            return true;
        }

        return b.EndsWith("." + a, StringComparison.Ordinal) || a.EndsWith("." + b, StringComparison.Ordinal);
    }

    private static bool IsRedirect(HttpStatusCode status)
        => status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private static bool IsHttp(Uri uri)
        => uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;

    private static Uri StripFragment(Uri uri)
    {
        if (string.IsNullOrEmpty(uri.Fragment))
        {
            return uri;
        }

        var builder = new UriBuilder(uri) { Fragment = string.Empty };
        return builder.Uri;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
