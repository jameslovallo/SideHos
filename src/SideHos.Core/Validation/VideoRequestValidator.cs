using System.Globalization;
using System.Text.RegularExpressions;
using SideHos.Core.Models;

namespace SideHos.Core.Validation;

public sealed record VideoValidationResult
{
    public NormalizedVideoRequest? Video { get; init; }
    public string? Error { get; init; }
    public bool IsValid => Video is not null;

    public static VideoValidationResult Valid(NormalizedVideoRequest video) => new() { Video = video };
    public static VideoValidationResult Invalid(string error) => new() { Error = error };
}

/// <summary>
/// Validates payloads coming from the local API and turns them into safe,
/// normalized requests. Nothing is fetched or trusted at this stage.
/// </summary>
public static partial class VideoRequestValidator
{
    public const int MaxVideosPerBatch = 20;
    public const int MaxUrlLength = 16384;
    public const int MaxTitleLength = 180;
    public const int MaxHeaderCount = 24;
    public const int MaxHeaderNameLength = 64;
    public const int MaxHeaderValueLength = 8192;
    public const int MaxCookieLength = 16384;

    public const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:142.0) Gecko/20100101 Firefox/142.0";

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".webm", ".mkv", ".mov", ".avi", ".flv", ".ogv", ".3gp", ".mpg", ".mpeg", ".ts",
    };

    private static readonly HashSet<string> ForbiddenRequestHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Content-Length", "Transfer-Encoding", "Connection", "Keep-Alive",
        "Proxy-Connection", "Upgrade", "TE", "Trailer", "Range", "If-Range", "Accept-Encoding",
    };

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"^[A-Za-z0-9!#$%&'*+\-.^_`|~]+$", RegexOptions.CultureInvariant)]
    private static partial Regex HeaderNameRegex();

    public static string? ValidateBatch(AddVideosRequest? request)
    {
        if (request?.Videos is null || request.Videos.Count == 0)
        {
            return "No videos were included in the request.";
        }

        if (request.Videos.Count > MaxVideosPerBatch)
        {
            return $"A request can contain at most {MaxVideosPerBatch} videos.";
        }

        return null;
    }

    public static VideoValidationResult Validate(VideoRequestDto? dto)
    {
        if (dto is null)
        {
            return VideoValidationResult.Invalid("The video entry was empty.");
        }

        var rawUrl = dto.Url?.Trim();
        if (string.IsNullOrEmpty(rawUrl))
        {
            return VideoValidationResult.Invalid("A video URL is required.");
        }

        if (rawUrl.Length > MaxUrlLength)
        {
            return VideoValidationResult.Invalid("The video URL is too long.");
        }

        if (rawUrl.StartsWith("blob:", StringComparison.OrdinalIgnoreCase))
        {
            return VideoValidationResult.Invalid(
                "This is a browser-only blob stream. It is tied to the tab and cannot be handed to SideHos.");
        }

        if (rawUrl.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return VideoValidationResult.Invalid("Data URLs are not supported. Use an http(s) stream URL.");
        }

        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var url) || !IsHttp(url) || string.IsNullOrEmpty(url.Host))
        {
            return VideoValidationResult.Invalid("Enter a valid http:// or https:// video URL.");
        }

        var pageUrl = TryHttpUri(dto.PageUrl);
        var referer = TryHttpUri(dto.Referer) ?? pageUrl;
        var origin = TryHttpUri(dto.Origin) is { } originUri
            ? originUri.GetLeftPart(UriPartial.Authority)
            : null;
        var poster = TryHttpUri(dto.Poster);

        var kind = ResolveKind(url, dto.Kind);
        var title = CleanTitle(dto.Title, url);
        var userAgent = Sanitize(dto.UserAgent, MaxHeaderValueLength) ?? DefaultUserAgent;
        var cookie = Sanitize(dto.Cookies, MaxCookieLength);
        var authorization = Sanitize(dto.Authorization, MaxHeaderValueLength);

        var extras = SanitizeExtraHeaders(dto.Headers);

        TimeSpan? duration = null;
        if (dto.DurationSeconds is { } seconds && double.IsFinite(seconds) && seconds > 0 && seconds < 7 * 24 * 3600)
        {
            duration = TimeSpan.FromSeconds(seconds);
        }

        var normalized = new NormalizedVideoRequest
        {
            Url = url,
            Kind = kind,
            Title = title,
            PageUrl = pageUrl,
            Referer = referer,
            Origin = origin,
            UserAgent = userAgent,
            Cookie = cookie,
            Authorization = authorization,
            ExtraHeaders = extras,
            Poster = poster,
            Duration = duration,
            IsLive = dto.IsLive,
            Autoplay = dto.Autoplay,
        };

        return VideoValidationResult.Valid(normalized);
    }

    /// <summary>
    /// Chooses a kind from the URL extension (which is reliable for manifests)
    /// and the extension-provided hint.
    /// </summary>
    public static StreamKind ResolveKind(Uri url, string? declaredKind)
    {
        var fromExtension = InferKindFromUrl(url);
        if (fromExtension is not null)
        {
            // Manifests and known media extensions are the most reliable signal;
            // the declared hint only fills the gap for extension-less URLs.
            return fromExtension.Value;
        }

        return StreamKindNames.Parse(declaredKind);
    }

    public static StreamKind? InferKindFromUrl(Uri url)
    {
        var extension = Path.GetExtension(url.AbsolutePath);
        if (extension.Equals(".m3u8", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".m3u", StringComparison.OrdinalIgnoreCase))
        {
            return StreamKind.Hls;
        }

        if (extension.Equals(".mpd", StringComparison.OrdinalIgnoreCase))
        {
            return StreamKind.Dash;
        }

        if (VideoExtensions.Contains(extension))
        {
            return StreamKind.File;
        }

        return null;
    }

    public static string CleanTitle(string? candidate, Uri url)
    {
        var cleaned = Sanitize(candidate, MaxTitleLength);
        if (!string.IsNullOrEmpty(cleaned))
        {
            return cleaned;
        }

        var host = url.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? url.Host[4..] : url.Host;
        var lastSegment = url.Segments.LastOrDefault()?.Trim('/');
        if (!string.IsNullOrEmpty(lastSegment))
        {
            var unescaped = Uri.UnescapeDataString(lastSegment);
            var withoutExtension = Path.GetFileNameWithoutExtension(unescaped);
            var generic = withoutExtension.Equals("master", StringComparison.OrdinalIgnoreCase) ||
                          withoutExtension.Equals("index", StringComparison.OrdinalIgnoreCase) ||
                          withoutExtension.Equals("playlist", StringComparison.OrdinalIgnoreCase) ||
                          withoutExtension.Equals("manifest", StringComparison.OrdinalIgnoreCase);
            if (!generic && !string.IsNullOrWhiteSpace(withoutExtension))
            {
                return Truncate(Sanitize(withoutExtension, MaxTitleLength)!, MaxTitleLength);
            }
        }

        return Truncate($"Video from {host}", MaxTitleLength);
    }

    /// <summary>Strips control characters and whitespace that could break text layout or HTTP headers.</summary>
    public static string? Sanitize(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var buffer = new char[value.Length];
        var length = 0;
        foreach (var ch in value)
        {
            if (ch is '\r' or '\n' or '\0' || char.IsControl(ch))
            {
                if (length > 0 && buffer[length - 1] != ' ')
                {
                    buffer[length++] = ' ';
                }

                continue;
            }

            if (length < buffer.Length)
            {
                buffer[length++] = ch;
            }
        }

        if (length == 0)
        {
            return null;
        }

        var collapsed = WhitespaceRegex().Replace(new string(buffer, 0, length), " ").Trim();
        if (collapsed.Length == 0)
        {
            return null;
        }

        return Truncate(collapsed, maxLength);
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength].TrimEnd();

    private static bool IsHttp(Uri uri)
        => uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
           uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

    private static Uri? TryHttpUri(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (trimmed.Length > MaxUrlLength)
        {
            return null;
        }

        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && IsHttp(uri) && !string.IsNullOrEmpty(uri.Host)
            ? uri
            : null;
    }

    private static IReadOnlyDictionary<string, string> SanitizeExtraHeaders(Dictionary<string, string>? headers)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (headers is null)
        {
            return result;
        }

        foreach (var (rawName, rawValue) in headers)
        {
            if (result.Count >= MaxHeaderCount)
            {
                break;
            }

            var name = rawName?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > MaxHeaderNameLength ||
                !HeaderNameRegex().IsMatch(name) || ForbiddenRequestHeaders.Contains(name))
            {
                continue;
            }

            var value = Sanitize(rawValue, name.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                ? MaxCookieLength
                : MaxHeaderValueLength);
            if (value is not null)
            {
                result[name] = value;
            }
        }

        return result;
    }
}
