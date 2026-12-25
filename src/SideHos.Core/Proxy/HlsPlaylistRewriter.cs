using System.Text;
using System.Text.RegularExpressions;

namespace SideHos.Core.Proxy;

/// <summary>
/// Rewrites every URI in an HLS playlist (segments, variant playlists, keys,
/// init segments, renditions) so that LibVLC fetches all of them through the
/// authenticated local proxy. Also resolves Stripchat's <c>#EXT-X-MOUFLON</c>
/// obfuscated segment URIs into ordinary segment lines.
/// </summary>
public static partial class HlsPlaylistRewriter
{
    private const string MouflonPschPrefix = "#EXT-X-MOUFLON:PSCH:";
    private const string MouflonUriPrefix = "#EXT-X-MOUFLON:URI:";
    private const string MouflonFilePrefix = "#EXT-X-MOUFLON:FILE:";
    private const string MouflonTagPrefix = "#EXT-X-MOUFLON:";
    private const string DefaultMouflonPkey = "Fq6m2TO2ZeBkRPm9";

    [GeneratedRegex("URI=\"([^\"]*)\"", RegexOptions.CultureInvariant)]
    private static partial Regex UriAttributeRegex();

    public static string Rewrite(string playlist, Uri playlistUri, Func<Uri, string> mapUri)
    {
        ArgumentNullException.ThrowIfNull(playlist);
        ArgumentNullException.ThrowIfNull(playlistUri);
        ArgumentNullException.ThrowIfNull(mapUri);

        var text = playlist.TrimStart('\uFEFF');
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var hadTrailingNewline = text.EndsWith('\n');
        var lines = new List<string>();
        var mouflonPkey = DefaultMouflonPkey;
        string? pendingMouflon = null;

        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var trimmedStart = line.TrimStart();
            if (trimmedStart.StartsWith('#'))
            {
                if (trimmedStart.StartsWith(MouflonPschPrefix, StringComparison.Ordinal))
                {
                    var value = trimmedStart[MouflonPschPrefix.Length..];
                    var colon = value.LastIndexOf(':');
                    if (colon >= 0)
                    {
                        value = value[(colon + 1)..];
                    }

                    if (value.Length > 0)
                    {
                        mouflonPkey = value;
                    }

                    // Non-standard tag; LibVLC only needs the resolved URIs.
                    continue;
                }

                if (trimmedStart.StartsWith(MouflonUriPrefix, StringComparison.Ordinal))
                {
                    pendingMouflon = MouflonPlaylistDecoder.DecryptUri(
                        trimmedStart[MouflonUriPrefix.Length..],
                        mouflonPkey);
                    continue;
                }

                if (trimmedStart.StartsWith(MouflonFilePrefix, StringComparison.Ordinal))
                {
                    pendingMouflon = MouflonPlaylistDecoder.DecryptFile(
                        trimmedStart[MouflonFilePrefix.Length..],
                        mouflonPkey);
                    continue;
                }

                if (trimmedStart.StartsWith(MouflonTagPrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                lines.Add(UriAttributeRegex().Replace(line, match =>
                {
                    var mapped = TryMapReference(match.Groups[1].Value, playlistUri, mapUri);
                    return mapped is null ? match.Value : $"URI=\"{mapped}\"";
                }));
            }
            else if (trimmedStart.Length > 0)
            {
                // A MOUFLON URI/FILE tag overrides the placeholder URI line that
                // follows it in the media playlist.
                var reference = pendingMouflon ?? line.Trim();
                pendingMouflon = null;
                lines.Add(TryMapReference(reference, playlistUri, mapUri) ?? line);
            }
            else
            {
                lines.Add(line);
            }
        }

        var output = string.Join(newline, lines);
        if (hadTrailingNewline && lines.Count > 0)
        {
            output += newline;
        }

        return output;
    }

    private static string? TryMapReference(string reference, Uri baseUri, Func<Uri, string> mapUri)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return null;
        }

        if (!Uri.TryCreate(baseUri, reference, out var resolved))
        {
            return null;
        }

        if (resolved.Scheme != Uri.UriSchemeHttp && resolved.Scheme != Uri.UriSchemeHttps)
        {
            // data:, skd:, file: and other non-HTTP references are left untouched.
            return null;
        }

        return mapUri(resolved);
    }
}
