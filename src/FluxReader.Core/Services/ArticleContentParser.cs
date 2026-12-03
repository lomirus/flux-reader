using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace FluxReader.Core.Services;

public static partial class ArticleContentParser
{
    private const string BlockedElementSelector =
        "script, style, iframe, frame, frameset, object, embed, applet, form, input, " +
        "button, textarea, select, option, meta, link, base, title, noscript, template";

    private static readonly HashSet<string> AllowedElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "abbr", "address", "article", "aside", "audio", "b", "bdi", "bdo",
        "blockquote", "br", "caption", "cite", "code", "col", "colgroup", "data",
        "dd", "del", "details", "dfn", "div", "dl", "dt", "em", "figcaption",
        "figure", "footer", "h1", "h2", "h3", "h4", "h5", "h6", "header",
        "hgroup", "hr", "i", "img", "ins", "kbd", "li", "main", "mark", "ol",
        "p", "picture", "pre", "q", "rp", "rt", "ruby", "s", "samp", "section",
        "small", "source", "span", "strong", "sub", "summary", "sup", "table",
        "tbody", "td", "tfoot", "th", "thead", "time", "tr", "u", "ul", "var",
        "video", "wbr"
    };

    private static readonly HashSet<string> BlockElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "li", "h1", "h2", "h3", "h4", "h5", "h6", "pre",
        "blockquote", "section", "article", "tr", "table", "ul", "ol",
        "dl", "dt", "dd", "figure", "figcaption"
    };

    private static readonly HashSet<string> GlobalAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "class", "dir", "id", "lang", "role", "title"
    };

    public static string PrepareHtml(
        string? value,
        Uri? baseUri,
        int maximumLength = 200_000)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumLength);
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var source = value.Length <= maximumLength
            ? value
            : string.Concat(value.AsSpan(0, maximumLength), "…");
        source = source.Trim();
        if (!ContainsHtmlMarkup(source))
        {
            return source;
        }

        var document = new HtmlParser().ParseDocument(source);
        var body = document.Body;
        if (body is null)
        {
            return string.Empty;
        }

        foreach (var element in body.QuerySelectorAll(BlockedElementSelector).ToArray())
        {
            element.Remove();
        }

        foreach (var element in body.QuerySelectorAll("*").ToArray())
        {
            if (!AllowedElements.Contains(element.LocalName))
            {
                Unwrap(element);
                continue;
            }

            PromoteLazyImageSource(element, baseUri);
            SanitizeAttributes(element, baseUri);
            ConfigureExternalLink(element);
        }

        return body.InnerHtml.Trim();
    }

    public static bool ContainsHtmlMarkup(string? value) =>
        !string.IsNullOrEmpty(value) && HtmlMarkupRegex().IsMatch(value);

    public static string ToPlainText(
        string? value,
        int maximumLength = 200_000,
        bool includeImageAlternativeText = true)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumLength);
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        string text;
        if (!ContainsHtmlMarkup(value))
        {
            text = WebUtility.HtmlDecode(value);
        }
        else
        {
            var document = new HtmlParser().ParseDocument(value);
            var body = document.Body;
            if (body is null)
            {
                return string.Empty;
            }

            foreach (var element in body.QuerySelectorAll(BlockedElementSelector).ToArray())
            {
                element.Remove();
            }

            var builder = new StringBuilder();
            AppendPlainText(body, builder, includeImageAlternativeText);
            text = builder.ToString();
        }

        text = NormalizePlainText(text);
        return LimitLength(text, maximumLength);
    }

    public static string CreatePreviewText(
        string? summary,
        string? content,
        int maximumLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumLength);
        var source = string.IsNullOrWhiteSpace(summary) ? content : summary;
        var text = ToPlainText(source, int.MaxValue, includeImageAlternativeText: false);
        var preview = string.Join(
            ' ',
            text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return LimitLength(preview, maximumLength);
    }

    private static void AppendPlainText(
        INode node,
        StringBuilder builder,
        bool includeImageAlternativeText)
    {
        foreach (var child in node.ChildNodes)
        {
            if (child is IText textNode)
            {
                builder.Append(textNode.Data);
                continue;
            }

            if (child is not IElement element)
            {
                continue;
            }

            if (element.LocalName.Equals("br", StringComparison.OrdinalIgnoreCase))
            {
                builder.Append('\n');
                continue;
            }

            if (element.LocalName.Equals("img", StringComparison.OrdinalIgnoreCase))
            {
                if (includeImageAlternativeText)
                {
                    var alt = element.GetAttribute("alt")?.Trim();
                    if (!string.IsNullOrWhiteSpace(alt))
                    {
                        builder.Append('\n').Append(alt).Append('\n');
                    }
                }

                continue;
            }

            AppendPlainText(element, builder, includeImageAlternativeText);
            if (BlockElements.Contains(element.LocalName))
            {
                builder.Append('\n');
            }
        }
    }

    private static string NormalizePlainText(string value)
    {
        var text = value.Replace('\u00A0', ' ');
        text = WindowsNewlineRegex().Replace(text, "\n");
        text = HorizontalWhitespaceRegex().Replace(text, " ");
        return ExcessiveNewlineRegex().Replace(text, "\n\n").Trim();
    }

    private static string LimitLength(string text, int maximumLength) =>
        text.Length <= maximumLength
            ? text
            : string.Concat(text.AsSpan(0, maximumLength), "…");

    private static void PromoteLazyImageSource(IElement element, Uri? baseUri)
    {
        if (!element.LocalName.Equals("img", StringComparison.OrdinalIgnoreCase) ||
            element.HasAttribute("src"))
        {
            return;
        }

        var lazySource = element.GetAttribute("data-src");
        var normalizedSource = NormalizeResourceUri(lazySource, baseUri, allowDataImage: true);
        if (normalizedSource is not null)
        {
            element.SetAttribute("src", normalizedSource);
        }
    }

    private static void SanitizeAttributes(IElement element, Uri? baseUri)
    {
        foreach (var attribute in element.Attributes.ToArray())
        {
            var name = attribute.Name;
            if (!IsAttributeAllowed(element.LocalName, name))
            {
                element.RemoveAttribute(name);
                continue;
            }

            if (name.Equals("href", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("cite", StringComparison.OrdinalIgnoreCase))
            {
                var normalizedUri = NormalizeLinkUri(attribute.Value, baseUri);
                if (normalizedUri is null)
                {
                    element.RemoveAttribute(name);
                }
                else
                {
                    element.SetAttribute(name, normalizedUri);
                }

                continue;
            }

            if (name.Equals("src", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("poster", StringComparison.OrdinalIgnoreCase))
            {
                var normalizedUri = NormalizeResourceUri(
                    attribute.Value,
                    baseUri,
                    allowDataImage: element.LocalName is "img" or "video");
                if (normalizedUri is null)
                {
                    element.RemoveAttribute(name);
                }
                else
                {
                    element.SetAttribute(name, normalizedUri);
                }
            }
        }
    }

    private static bool IsAttributeAllowed(string elementName, string attributeName)
    {
        if (GlobalAttributes.Contains(attributeName) ||
            attributeName.StartsWith("aria-", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return elementName.ToLowerInvariant() switch
        {
            "a" => attributeName.Equals("href", StringComparison.OrdinalIgnoreCase),
            "audio" => IsOneOf(attributeName, "controls", "loop", "muted", "preload", "src"),
            "blockquote" or "q" or "del" or "ins" =>
                IsOneOf(attributeName, "cite", "datetime"),
            "col" or "colgroup" => attributeName.Equals("span", StringComparison.OrdinalIgnoreCase),
            "data" => attributeName.Equals("value", StringComparison.OrdinalIgnoreCase),
            "details" => attributeName.Equals("open", StringComparison.OrdinalIgnoreCase),
            "img" => IsOneOf(attributeName, "alt", "height", "loading", "src", "width"),
            "li" => attributeName.Equals("value", StringComparison.OrdinalIgnoreCase),
            "ol" => IsOneOf(attributeName, "reversed", "start", "type"),
            "source" => IsOneOf(attributeName, "media", "src", "type"),
            "td" or "th" => IsOneOf(attributeName, "colspan", "rowspan", "scope"),
            "time" => attributeName.Equals("datetime", StringComparison.OrdinalIgnoreCase),
            "video" => IsOneOf(
                attributeName,
                "controls",
                "height",
                "loop",
                "muted",
                "playsinline",
                "poster",
                "preload",
                "src",
                "width"),
            _ => false
        };
    }

    private static void ConfigureExternalLink(IElement element)
    {
        if (!element.LocalName.Equals("a", StringComparison.OrdinalIgnoreCase) ||
            element.GetAttribute("href") is not { } href ||
            href.StartsWith('#'))
        {
            return;
        }

        element.SetAttribute("target", "_blank");
        element.SetAttribute("rel", "noopener noreferrer");
    }

    private static bool IsOneOf(string value, params string[] candidates) =>
        candidates.Any(candidate => value.Equals(candidate, StringComparison.OrdinalIgnoreCase));

    private static string? NormalizeLinkUri(string? value, Uri? baseUri)
    {
        var candidate = WebUtility.HtmlDecode(value ?? string.Empty).Trim();
        if (candidate.StartsWith('#'))
        {
            return candidate;
        }

        if (HttpUri.TryCreate(candidate, baseUri, out var httpUri))
        {
            return httpUri.AbsoluteUri;
        }

        var success = baseUri is null
            ? Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            : Uri.TryCreate(baseUri, candidate, out uri);
        return success && uri is not null && uri.Scheme == Uri.UriSchemeMailto
            ? uri.AbsoluteUri
            : null;
    }

    private static string? NormalizeResourceUri(
        string? value,
        Uri? baseUri,
        bool allowDataImage)
    {
        var candidate = WebUtility.HtmlDecode(value ?? string.Empty).Trim();
        if (allowDataImage && SafeDataImageRegex().IsMatch(candidate))
        {
            return candidate;
        }

        return HttpUri.TryCreate(candidate, baseUri, out var uri)
            ? uri.AbsoluteUri
            : null;
    }

    private static void Unwrap(IElement element)
    {
        var parent = element.Parent;
        if (parent is null)
        {
            return;
        }

        while (element.FirstChild is { } child)
        {
            parent.InsertBefore(child, element);
        }

        element.Remove();
    }

    [GeneratedRegex(@"<\s*/?\s*[A-Za-z][^>]*>", RegexOptions.Singleline)]
    private static partial Regex HtmlMarkupRegex();

    [GeneratedRegex(@"^data:image/(?:avif|gif|jpeg|png|webp);base64,[A-Za-z0-9+/=\r\n]+$", RegexOptions.IgnoreCase)]
    private static partial Regex SafeDataImageRegex();

    [GeneratedRegex(@"\r\n?")]
    private static partial Regex WindowsNewlineRegex();

    [GeneratedRegex(@"[\t\f\v ]+")]
    private static partial Regex HorizontalWhitespaceRegex();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ExcessiveNewlineRegex();
}
