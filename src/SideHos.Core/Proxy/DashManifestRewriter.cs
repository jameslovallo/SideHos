using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace SideHos.Core.Proxy;

/// <summary>
/// Rewrites DASH manifest URL references so that LibVLC loads every segment
/// through the authenticated local proxy. BaseURL inheritance and template
/// placeholders such as <c>$Number$</c> are preserved.
/// </summary>
public static class DashManifestRewriter
{
    private static readonly HashSet<string> UrlTextElements = new(StringComparer.Ordinal) { "BaseURL", "Location" };

    private static readonly HashSet<string> AlwaysUrlAttributes = new(StringComparer.Ordinal)
    {
        "media", "initialization", "sourceURL", "bitstreamSwitching",
    };

    public static string Rewrite(string manifest, Uri manifestUri, Func<Uri, string> mapUri)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(manifestUri);
        ArgumentNullException.ThrowIfNull(mapUri);

        var document = XDocument.Parse(manifest.TrimStart('\uFEFF'), LoadOptions.PreserveWhitespace);
        if (document.Root is null)
        {
            return manifest;
        }

        ProcessElement(document.Root, manifestUri, mapUri);

        // The proxy returns UTF-8, so drop any original encoding declaration and let
        // the XML declaration be implied.
        document.Declaration = null;
        return document.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>
    /// Keeps one video <c>Representation</c> per video <c>AdaptationSet</c> so
    /// the stream matches the target display height: the smallest resolution
    /// that is at least the target height, else the largest one. Higher
    /// bandwidth breaks ties. Manifests without sized video representations are
    /// returned unchanged.
    /// </summary>
    public static string SelectVideoHeight(string manifest, int targetHeight)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (targetHeight <= 0)
        {
            return manifest;
        }

        XDocument document;
        try
        {
            document = XDocument.Parse(manifest.TrimStart('\uFEFF'), LoadOptions.PreserveWhitespace);
        }
        catch (XmlException)
        {
            return manifest;
        }

        if (document.Root is null)
        {
            return manifest;
        }

        var changed = false;
        foreach (var adaptation in document.Root.Descendants().Where(element => NameIs(element, "AdaptationSet")))
        {
            if (!IsVideoAdaptationSet(adaptation))
            {
                continue;
            }

            var representations = adaptation.Elements().Where(element => NameIs(element, "Representation")).ToList();
            if (representations.Count < 2)
            {
                continue;
            }

            var sized = representations
                .Select(element => new RepresentationSize(
                    element,
                    ParseUInt(element.Attribute("height")?.Value),
                    ParseULong(element.Attribute("bandwidth")?.Value)))
                .Where(item => item.Height > 0)
                .ToList();
            if (sized.Count < 2)
            {
                continue;
            }

            var target = (uint)targetHeight;
            var selected = sized
                .Where(item => item.Height >= target)
                .OrderBy(item => item.Height)
                .ThenByDescending(item => item.Bandwidth)
                .FirstOrDefault() ??
                sized
                    .OrderByDescending(item => item.Height)
                    .ThenByDescending(item => item.Bandwidth)
                    .First();

            foreach (var item in sized)
            {
                if (!ReferenceEquals(item, selected))
                {
                    item.Element.Remove();
                    changed = true;
                }
            }
        }

        if (!changed)
        {
            return manifest;
        }

        document.Declaration = null;
        return document.ToString(SaveOptions.DisableFormatting);
    }

    private static bool IsVideoAdaptationSet(XElement adaptation)
    {
        var mimeType = adaptation.Attribute("mimeType")?.Value ?? string.Empty;
        if (mimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var contentType = adaptation.Attribute("contentType")?.Value ?? string.Empty;
        return contentType.Equals("video", StringComparison.OrdinalIgnoreCase);
    }

    private static uint ParseUInt(string? value)
    {
        uint.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed);
        return parsed;
    }

    private static ulong ParseULong(string? value)
    {
        ulong.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed);
        return parsed;
    }

    private sealed record RepresentationSize(XElement Element, uint Height, ulong Bandwidth);

    private static void ProcessElement(XElement element, Uri inheritedBase, Func<Uri, string> mapUri)
    {
        var effectiveBase = inheritedBase;
        var baseResolved = false;

        // A BaseURL child applies to its parent and all descendants. Resolve it against
        // the inherited base and rewrite it first so siblings and children can reuse it.
        foreach (var baseElement in element.Elements().Where(e => NameIs(e, "BaseURL")).ToList())
        {
            var raw = baseElement.Value.Trim();
            baseElement.RemoveNodes();
            if (TryResolve(inheritedBase, raw, out var resolved))
            {
                baseElement.Add(new XText(mapUri(resolved)));
                if (!baseResolved)
                {
                    effectiveBase = resolved;
                    baseResolved = true;
                }
            }
            else
            {
                baseElement.Add(new XText(raw));
            }
        }

        if (!NameIs(element, "BaseURL"))
        {
            RewriteUrlAttributes(element, effectiveBase, mapUri);

            if (NameIs(element, "Location"))
            {
                var raw = element.Value.Trim();
                if (TryResolve(effectiveBase, raw, out var resolved))
                {
                    element.RemoveNodes();
                    element.Add(new XText(mapUri(resolved)));
                }
            }
        }

        foreach (var child in element.Elements())
        {
            if (NameIs(child, "BaseURL"))
            {
                continue;
            }

            ProcessElement(child, effectiveBase, mapUri);
        }
    }

    private static void RewriteUrlAttributes(XElement element, Uri effectiveBase, Func<Uri, string> mapUri)
    {
        foreach (var attribute in element.Attributes())
        {
            if (!attribute.IsNamespaceDeclaration && attribute.Name.Namespace != XNamespace.None)
            {
                continue;
            }

            if (!IsUrlAttribute(element, attribute.Name.LocalName))
            {
                continue;
            }

            if (TryResolve(effectiveBase, attribute.Value.Trim(), out var resolved))
            {
                attribute.Value = mapUri(resolved);
            }
        }
    }

    private static bool IsUrlAttribute(XElement element, string attributeName)
    {
        if (AlwaysUrlAttributes.Contains(attributeName))
        {
            return true;
        }

        // SegmentURL@index points to an index segment; SegmentBase@indexRange is a byte range
        // and deliberately does not match here.
        return NameIs(element, "SegmentURL") && attributeName == "index";
    }

    private static bool TryResolve(Uri baseUri, string reference, out Uri resolved)
    {
        resolved = null!;
        if (string.IsNullOrEmpty(reference) || reference.StartsWith('#'))
        {
            return false;
        }

        if (!Uri.TryCreate(baseUri, reference, out var candidate))
        {
            return false;
        }

        if (candidate.Scheme != Uri.UriSchemeHttp && candidate.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        resolved = candidate;
        return true;
    }

    private static bool NameIs(XElement element, string localName)
        => string.Equals(element.Name.LocalName, localName, StringComparison.Ordinal);
}
