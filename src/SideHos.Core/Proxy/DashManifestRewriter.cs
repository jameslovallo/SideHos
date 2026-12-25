using System.Globalization;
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
