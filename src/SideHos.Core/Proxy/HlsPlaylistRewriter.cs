using System.Globalization;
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

    [GeneratedRegex(@"RESOLUTION\s*=\s*(\d+)\s*[xX]\s*(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex ResolutionAttributeRegex();

    [GeneratedRegex(@"BANDWIDTH\s*=\s*(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex BandwidthAttributeRegex();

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

    /// <summary>
    /// Picks the variant that fits <paramref name="targetHeight"/> from an HLS
    /// master playlist: the smallest variant that is at least the target
    /// height, or the largest variant when every variant is smaller. Higher
    /// bandwidth breaks ties. Media playlists, an unknown target height, and
    /// masters without RESOLUTION attributes are returned unchanged.
    /// </summary>
    public static string SelectVariantForHeight(string playlist, int targetHeight)
    {
        ArgumentNullException.ThrowIfNull(playlist);

        const string streamInfPrefix = "#EXT-X-STREAM-INF:";
        if (targetHeight <= 0 || !playlist.Contains(streamInfPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return playlist;
        }

        var isCrlf = playlist.Contains("\r\n", StringComparison.Ordinal);
        var rawLines = playlist.Split('\n');
        var lines = isCrlf
            ? rawLines.Select(line => line.TrimEnd('\r')).ToArray()
            : rawLines;

        var variants = new List<VariantSpan>();
        for (var index = 0; index < lines.Length; index++)
        {
            var trimmed = lines[index].Trim();
            if (!trimmed.StartsWith(streamInfPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var attributes = trimmed[streamInfPrefix.Length..];
            uint height = 0;
            ulong bandwidth = 0;
            var resolution = ResolutionAttributeRegex().Match(attributes);
            if (resolution.Success)
            {
                uint.TryParse(resolution.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out height);
            }

            var bandwidthMatch = BandwidthAttributeRegex().Match(attributes);
            if (bandwidthMatch.Success)
            {
                ulong.TryParse(bandwidthMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out bandwidth);
            }

            var uriIndex = -1;
            for (var next = index + 1; next < lines.Length; next++)
            {
                var candidate = lines[next].Trim();
                if (candidate.Length == 0)
                {
                    continue;
                }

                if (candidate[0] == '#')
                {
                    if (candidate.StartsWith(streamInfPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }

                    continue;
                }

                uriIndex = next;
                break;
            }

            if (uriIndex >= 0)
            {
                variants.Add(new VariantSpan(index, uriIndex, height, bandwidth));
            }
        }

        var sized = variants.Where(variant => variant.Height > 0).ToList();
        if (sized.Count == 0)
        {
            return playlist;
        }

        var target = (uint)targetHeight;
        var selected = sized
            .Where(variant => variant.Height >= target)
            .OrderBy(variant => variant.Height)
            .ThenByDescending(variant => variant.Bandwidth)
            .FirstOrDefault() ??
            sized
                .OrderByDescending(variant => variant.Height)
                .ThenByDescending(variant => variant.Bandwidth)
                .First();

        var remove = new bool[lines.Length];
        foreach (var variant in variants)
        {
            if (ReferenceEquals(variant, selected))
            {
                continue;
            }

            for (var index = variant.TagIndex; index <= variant.UriIndex; index++)
            {
                remove[index] = true;
            }
        }

        var kept = new List<string>(lines.Length);
        for (var index = 0; index < lines.Length; index++)
        {
            if (!remove[index])
            {
                kept.Add(lines[index]);
            }
        }

        var newline = isCrlf ? "\r\n" : "\n";
        return string.Join(newline, kept);
    }

    private sealed class VariantSpan
    {
        public VariantSpan(int tagIndex, int uriIndex, uint height, ulong bandwidth)
        {
            TagIndex = tagIndex;
            UriIndex = uriIndex;
            Height = height;
            Bandwidth = bandwidth;
        }

        public int TagIndex { get; }
        public int UriIndex { get; }
        public uint Height { get; }
        public ulong Bandwidth { get; }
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
