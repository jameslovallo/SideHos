using System.Globalization;
using SideHos.Core.Proxy;

namespace SideHos.Core.Favorites;

public sealed record MediaSegment(string Url, double Duration);

public sealed class MediaPlaylist
{
    public int TargetDuration { get; init; } = 6;
    public ulong MediaSequence { get; init; }
    public bool Ended { get; init; }
    public bool Encrypted { get; init; }
    public string InitializationUrl { get; init; } = string.Empty;
    public List<MediaSegment> Segments { get; init; } = [];
}

/// <summary>Parses HLS media playlists and decodes Stripchat MOUFLON URIs.</summary>
public static class MediaPlaylistParser
{
    public static MediaPlaylist Parse(string text, string baseUrl)
    {
        var targetDuration = 6;
        ulong mediaSequence = 0;
        var ended = false;
        var encrypted = false;
        var initializationUrl = string.Empty;
        var segments = new List<MediaSegment>();
        var pendingDuration = 0.0;
        var hasPendingDuration = false;
        var pendingMouflon = string.Empty;
        var mouflonPkey = "Fq6m2TO2ZeBkRPm9";

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("#EXT-X-TARGETDURATION:", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(line["#EXT-X-TARGETDURATION:".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var duration) &&
                    duration > 0)
                {
                    targetDuration = duration;
                }

                continue;
            }

            if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.OrdinalIgnoreCase))
            {
                ulong.TryParse(line["#EXT-X-MEDIA-SEQUENCE:".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out mediaSequence);
                continue;
            }

            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                var value = line["#EXTINF:".Length..].Split(',')[0];
                double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out pendingDuration);
                hasPendingDuration = true;
                continue;
            }

            if (line.StartsWith("#EXT-X-ENDLIST", StringComparison.OrdinalIgnoreCase))
            {
                ended = true;
                continue;
            }

            if (line.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase))
            {
                var attributes = line["#EXT-X-KEY:".Length..];
                if (!attributes.Contains("METHOD=NONE", StringComparison.OrdinalIgnoreCase))
                {
                    encrypted = true;
                }

                continue;
            }

            if (line.StartsWith("#EXT-X-MAP:", StringComparison.OrdinalIgnoreCase))
            {
                var uri = ExtractQuotedAttribute(line["#EXT-X-MAP:".Length..], "URI");
                if (!string.IsNullOrEmpty(uri) && string.IsNullOrEmpty(initializationUrl))
                {
                    initializationUrl = ResolveUrl(baseUrl, uri);
                }

                continue;
            }

            if (line.StartsWith("#EXT-X-MOUFLON:PSCH:", StringComparison.OrdinalIgnoreCase))
            {
                var value = line["#EXT-X-MOUFLON:PSCH:".Length..];
                var colon = value.LastIndexOf(':');
                if (colon >= 0)
                {
                    value = value[(colon + 1)..];
                }

                if (value.Length > 0)
                {
                    mouflonPkey = value;
                }

                continue;
            }

            if (line.StartsWith("#EXT-X-MOUFLON:URI:", StringComparison.OrdinalIgnoreCase))
            {
                pendingMouflon = MouflonPlaylistDecoder.DecryptUri(
                    line["#EXT-X-MOUFLON:URI:".Length..],
                    mouflonPkey);
                continue;
            }

            if (line.StartsWith("#EXT-X-MOUFLON:FILE:", StringComparison.OrdinalIgnoreCase))
            {
                pendingMouflon = MouflonPlaylistDecoder.DecryptFile(
                    line["#EXT-X-MOUFLON:FILE:".Length..],
                    mouflonPkey);
                continue;
            }

            if (line.StartsWith("#EXT-X-MOUFLON:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (line[0] == '#')
            {
                continue;
            }

            var uriLine = pendingMouflon.Length > 0 ? pendingMouflon : line;
            pendingMouflon = string.Empty;
            if (hasPendingDuration)
            {
                segments.Add(new MediaSegment(ResolveUrl(baseUrl, uriLine), pendingDuration));
                pendingDuration = 0;
                hasPendingDuration = false;
            }
        }

        return new MediaPlaylist
        {
            TargetDuration = targetDuration,
            MediaSequence = mediaSequence,
            Ended = ended,
            Encrypted = encrypted,
            InitializationUrl = initializationUrl,
            Segments = segments,
        };
    }

    private static string ExtractQuotedAttribute(string attributes, string name)
    {
        var marker = name + "=\"";
        var index = attributes.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return string.Empty;
        }

        var start = index + marker.Length;
        var end = attributes.IndexOf('"', start);
        return end < 0 ? string.Empty : attributes[start..end];
    }

    private static string ResolveUrl(string baseUrl, string reference)
    {
        if (Uri.TryCreate(reference, UriKind.Absolute, out var absolute))
        {
            return absolute.AbsoluteUri;
        }

        return Uri.TryCreate(new Uri(baseUrl), reference, out var resolved) ? resolved.AbsoluteUri : reference;
    }
}
