using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using FluxReader.Core.Models;

namespace FluxReader.Core.Services;

public sealed class RssFeedParser
{
    private const long MaximumDocumentCharacters = 20_000_000;
    private static readonly XNamespace AtomNamespace = "http://www.w3.org/2005/Atom";
    private readonly Func<RssParserString, string> _getString;

    public RssFeedParser(Func<RssParserString, string> getString)
    {
        ArgumentNullException.ThrowIfNull(getString);
        _getString = getString;
    }

    public async Task<ParsedFeed> ParseAsync(Stream stream, Uri sourceUri, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(sourceUri);

        try
        {
            var settings = new XmlReaderSettings
            {
                Async = true,
                DtdProcessing = DtdProcessing.Prohibit,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                MaxCharactersInDocument = MaximumDocumentCharacters,
                XmlResolver = null
            };

            using var reader = XmlReader.Create(stream, settings, sourceUri.AbsoluteUri);
            var document = await XDocument.LoadAsync(
                reader,
                LoadOptions.SetBaseUri,
                cancellationToken);

            var root = document.Root ?? throw new RssParseException(_getString(RssParserString.EmptyContent));
            return root.Name.LocalName.Equals("feed", StringComparison.OrdinalIgnoreCase)
                ? ParseAtom(root, sourceUri)
                : ParseRss(root, sourceUri);
        }
        catch (RssParseException)
        {
            throw;
        }
        catch (Exception exception) when (exception is XmlException or InvalidOperationException)
        {
            throw new RssParseException(_getString(RssParserString.ParseFailed), exception);
        }
    }

    private ParsedFeed ParseRss(XElement root, Uri sourceUri)
    {
        var rootName = root.Name.LocalName;
        var isRdf = rootName.Equals("RDF", StringComparison.OrdinalIgnoreCase);
        var isRss = rootName.Equals("rss", StringComparison.OrdinalIgnoreCase) ||
                    rootName.Equals("channel", StringComparison.OrdinalIgnoreCase);
        if (!isRdf && !isRss)
        {
            throw new RssParseException(_getString(RssParserString.InvalidFormat));
        }

        var channel = rootName.Equals("channel", StringComparison.OrdinalIgnoreCase)
            ? root
            : Child(root, "channel")
              ?? throw new RssParseException(_getString(RssParserString.MissingRssChannel));
        var title = CleanTitle(Value(channel, "title"), sourceUri.Host);
        var siteUri = ParseUri(Value(channel, "link"), sourceUri);
        var iconUri = RssIcon(root, channel, sourceUri);
        var description = ArticleContentParser.ToPlainText(Value(channel, "description"), 4_000, includeImageAlternativeText: false);
        var itemParent = isRdf ? root : channel;
        var itemElements = itemParent.Elements().Where(element =>
            element.Name.LocalName.Equals("item", StringComparison.OrdinalIgnoreCase));

        var articles = itemElements.Select(item => ParseRssItem(item, sourceUri)).ToArray();
        return new ParsedFeed(title, siteUri, iconUri, description, articles)
        {
            NextPageUri = FindFeedLink(channel, sourceUri, AtomNamespace, "next"),
            PreviousArchiveUri = FindFeedLink(channel, sourceUri, AtomNamespace, "prev-archive")
        };
    }

    private ParsedArticle ParseRssItem(XElement item, Uri sourceUri)
    {
        var link = ParseUri(Value(item, "link"), sourceUri);
        var title = CleanTitle(Value(item, "title"), _getString(RssParserString.UntitledArticle));
        var author = FirstValue(item, "creator", "author");
        var publishedAt = ParseDate(FirstValue(item, "pubDate", "date", "published", "updated"));
        var summaryMarkup = FirstMarkupValue(item, "description", "summary");
        var contentMarkup = FirstMarkupValue(item, "encoded", "content");
        var summary = ArticleContentParser.ToPlainText(summaryMarkup, 2_000, includeImageAlternativeText: false);
        var content = ArticleContentParser.PrepareHtml(
            string.IsNullOrWhiteSpace(contentMarkup) ? summaryMarkup : contentMarkup,
            link ?? sourceUri);
        var externalId = FirstValue(item, "guid", "id");

        return new ParsedArticle(
            BuildExternalId(externalId, link, title, publishedAt),
            title,
            link,
            ArticleContentParser.ToPlainText(author, 300, includeImageAlternativeText: false),
            publishedAt,
            summary,
            content);
    }

    private ParsedFeed ParseAtom(XElement root, Uri sourceUri)
    {
        var title = CleanTitle(Value(root, "title"), sourceUri.Host);
        var siteUri = AtomLink(root, sourceUri);
        var iconUri = ParseUri(FirstValue(root, "icon", "logo"), sourceUri);
        var description = ArticleContentParser.ToPlainText(FirstValue(root, "subtitle", "tagline"), 4_000, includeImageAlternativeText: false);
        var entries = root.Elements().Where(element =>
            element.Name.LocalName.Equals("entry", StringComparison.OrdinalIgnoreCase));

        var articles = entries.Select(entry => ParseAtomEntry(entry, sourceUri)).ToArray();
        return new ParsedFeed(title, siteUri, iconUri, description, articles)
        {
            NextPageUri = FindFeedLink(root, sourceUri, root.Name.Namespace, "next"),
            PreviousArchiveUri = FindFeedLink(root, sourceUri, root.Name.Namespace, "prev-archive")
        };
    }

    private static Uri? FindFeedLink(XElement parent, Uri sourceUri, XNamespace linkNamespace, string relation)
    {
        foreach (var link in parent.Elements(linkNamespace + "link"))
        {
            if ((string?)link.Attribute("rel") != relation)
            {
                continue;
            }

            var baseUri = sourceUri;
            foreach (var element in link.AncestorsAndSelf().Reverse())
            {
                baseUri = ParseUri((string?)element.Attribute(XNamespace.Xml + "base"), baseUri) ?? baseUri;
            }

            var uri = ParseUri((string?)link.Attribute("href"), baseUri);
            if (uri is not null)
            {
                return uri;
            }
        }

        return null;
    }

    private ParsedArticle ParseAtomEntry(XElement entry, Uri sourceUri)
    {
        var link = AtomLink(entry, sourceUri);
        var title = CleanTitle(Value(entry, "title"), _getString(RssParserString.UntitledArticle));
        var authorElement = Child(entry, "author");
        var author = authorElement is null ? string.Empty : FirstValue(authorElement, "name", "email");
        var publishedAt = ParseDate(FirstValue(entry, "published", "updated", "issued", "modified"));
        var summaryMarkup = MarkupValue(entry, "summary");
        var contentMarkup = MarkupValue(entry, "content");
        var summary = ArticleContentParser.ToPlainText(summaryMarkup, 2_000, includeImageAlternativeText: false);
        var content = ArticleContentParser.PrepareHtml(
            string.IsNullOrWhiteSpace(contentMarkup) ? summaryMarkup : contentMarkup,
            link ?? sourceUri);

        return new ParsedArticle(
            BuildExternalId(Value(entry, "id"), link, title, publishedAt),
            title,
            link,
            ArticleContentParser.ToPlainText(author, 300, includeImageAlternativeText: false),
            publishedAt,
            summary,
            content);
    }

    private static Uri? AtomLink(XElement parent, Uri sourceUri)
    {
        var links = parent.Elements().Where(element =>
            element.Name.LocalName.Equals("link", StringComparison.OrdinalIgnoreCase));
        var link = links.FirstOrDefault(element =>
                       string.IsNullOrWhiteSpace((string?)element.Attribute("rel")) ||
                       string.Equals((string?)element.Attribute("rel"), "alternate", StringComparison.OrdinalIgnoreCase))
                   ?? links.FirstOrDefault();

        return ParseUri((string?)link?.Attribute("href") ?? link?.Value, sourceUri);
    }

    private static Uri? RssIcon(XElement root, XElement channel, Uri sourceUri)
    {
        var image = Child(channel, "image") ??
                    (root.Name.LocalName.Equals("RDF", StringComparison.OrdinalIgnoreCase)
                        ? Child(root, "image")
                        : null);
        var imageUrl = image is null ? null : FirstValue(image, "url");
        if (string.IsNullOrWhiteSpace(imageUrl) && image is not null)
        {
            imageUrl = (string?)image.Attributes().FirstOrDefault(attribute =>
                attribute.Name.LocalName.Equals("resource", StringComparison.OrdinalIgnoreCase) ||
                attribute.Name.LocalName.Equals("href", StringComparison.OrdinalIgnoreCase));
        }

        return ParseUri(imageUrl, sourceUri);
    }

    private static string BuildExternalId(string? id, Uri? link, string title, DateTimeOffset? publishedAt)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            return id.Trim();
        }

        if (link is not null)
        {
            return link.AbsoluteUri;
        }

        var fallback = $"{title}\n{publishedAt:O}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fallback)));
    }

    private static Uri? ParseUri(string? value, Uri sourceUri) =>
        HttpUri.TryCreate(value, sourceUri);

    private static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTimeOffset.TryParse(
            value.Trim(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal,
            out var result)
            ? result
            : null;
    }

    private static XElement? Child(XContainer parent, string localName) =>
        parent.Elements().FirstOrDefault(element =>
            element.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase));

    private static string Value(XContainer parent, string localName) =>
        Child(parent, localName)?.Value?.Trim() ?? string.Empty;

    private static string FirstValue(XContainer parent, params string[] localNames)
    {
        foreach (var localName in localNames)
        {
            var value = Value(parent, localName);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return string.Empty;
    }

    private static string MarkupValue(XContainer parent, string localName)
    {
        var element = Child(parent, localName);
        if (element is null)
        {
            return string.Empty;
        }

        if (!element.HasElements)
        {
            return element.Value.Trim();
        }

        return string.Concat(element.Nodes().Select(node =>
            node is XCData cdata
                ? cdata.Value
                : node.ToString(SaveOptions.DisableFormatting))).Trim();
    }

    private static string FirstMarkupValue(XContainer parent, params string[] localNames)
    {
        foreach (var localName in localNames)
        {
            var value = MarkupValue(parent, localName);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return string.Empty;
    }

    private static string CleanTitle(string? title, string fallback)
    {
        var result = ArticleContentParser.ToPlainText(title, 500, includeImageAlternativeText: false);
        return string.IsNullOrWhiteSpace(result) ? fallback : result;
    }

}
