using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using FluxReader.Core.Models;

namespace FluxReader.Core.Services;

public sealed class RssFeedParser
{
    private const long MaximumDocumentCharacters = 20_000_000;
    private const int MaximumPeekBytes = 4_096;
    private const string JsonFeedVersionPrefix = "https://jsonfeed.org/version/";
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
            var (firstByte, parseStream, ownsStream) = await PeekFirstContentByteAsync(stream, cancellationToken);
            try
            {
                if (firstByte is null)
                {
                    throw new RssParseException(_getString(RssParserString.EmptyContent));
                }

                if (firstByte == (byte)'{')
                {
                    return await ParseJsonFeedAsync(parseStream, sourceUri, cancellationToken);
                }

                return await ParseXmlFeedAsync(parseStream, sourceUri, cancellationToken);
            }
            finally
            {
                if (ownsStream)
                {
                    await parseStream.DisposeAsync();
                }
            }
        }
        catch (RssParseException)
        {
            throw;
        }
        catch (Exception exception) when (exception is XmlException or JsonException or InvalidOperationException)
        {
            throw new RssParseException(_getString(RssParserString.ParseFailed), exception);
        }
    }

    private async Task<ParsedFeed> ParseXmlFeedAsync(Stream stream, Uri sourceUri, CancellationToken cancellationToken)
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

    private async Task<ParsedFeed> ParseJsonFeedAsync(Stream stream, Uri sourceUri, CancellationToken cancellationToken)
    {
        using var document = await JsonDocument.ParseAsync(
            stream,
            new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 64
            },
            cancellationToken);

        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new RssParseException(_getString(RssParserString.InvalidFormat));
        }

        var version = GetJsonString(root, "version");
        if (string.IsNullOrWhiteSpace(version) ||
            !version.StartsWith(JsonFeedVersionPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new RssParseException(_getString(RssParserString.InvalidFormat));
        }

        var title = CleanTitle(GetJsonString(root, "title"), sourceUri.Host);
        var siteUri = ParseUri(GetJsonString(root, "home_page_url"), sourceUri);
        var iconUri = ParseUri(GetJsonString(root, "icon"), sourceUri) ??
                      ParseUri(GetJsonString(root, "favicon"), sourceUri);
        var description = ArticleContentParser.ToPlainText(
            GetJsonString(root, "description"),
            4_000,
            includeImageAlternativeText: false);
        var nextPageUri = ParseUri(GetJsonString(root, "next_url"), sourceUri);
        var feedAuthors = ExtractJsonAuthors(root, sourceUri);

        var articles = new List<ParsedArticle>();
        if (root.TryGetProperty("items", out var itemsElement) && itemsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in itemsElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                {
                    articles.Add(ParseJsonItem(item, sourceUri, feedAuthors));
                }
            }
        }

        return new ParsedFeed(title, siteUri, iconUri, description, articles)
        {
            NextPageUri = nextPageUri
        };
    }

    private ParsedArticle ParseJsonItem(
        JsonElement item,
        Uri sourceUri,
        JsonAuthors feedAuthors)
    {
        var link = ParseUri(GetJsonString(item, "url"), sourceUri) ??
                   ParseUri(GetJsonString(item, "external_url"), sourceUri);
        var title = CleanTitle(GetJsonString(item, "title"), _getString(RssParserString.UntitledArticle));
        var authors = ExtractJsonAuthors(item, sourceUri);
        if (!authors.HasValue)
        {
            authors = feedAuthors;
        }

        var publishedAt = ParseDate(
            GetJsonString(item, "date_published") ?? GetJsonString(item, "date_modified"));
        var summaryRaw = GetJsonString(item, "summary");
        var contentHtml = GetJsonString(item, "content_html");
        var contentText = GetJsonString(item, "content_text");
        var summarySource = !string.IsNullOrWhiteSpace(summaryRaw)
            ? summaryRaw
            : !string.IsNullOrWhiteSpace(contentText)
                ? contentText
                : contentHtml;
        var summary = ArticleContentParser.ToPlainText(summarySource, 2_000, includeImageAlternativeText: false);

        string content;
        if (!string.IsNullOrWhiteSpace(contentHtml))
        {
            content = ArticleContentParser.PrepareHtml(contentHtml, link ?? sourceUri);
        }
        else if (!string.IsNullOrWhiteSpace(contentText))
        {
            content = PreparePlainTextContent(contentText);
        }
        else if (!string.IsNullOrWhiteSpace(summaryRaw))
        {
            content = PreparePlainTextContent(summaryRaw);
        }
        else
        {
            content = string.Empty;
        }

        var externalId = GetJsonId(item, "id");
        return new ParsedArticle(
            BuildExternalId(externalId, link, title, publishedAt),
            title,
            link,
            ArticleContentParser.ToPlainText(authors.Name, 300, includeImageAlternativeText: false),
            publishedAt,
            summary,
            content)
        {
            AuthorAvatarUri = authors.AvatarUri
        };
    }

    private static JsonAuthors ExtractJsonAuthors(JsonElement container, Uri sourceUri)
    {
        if (container.TryGetProperty("authors", out var authorsElement) &&
            authorsElement.ValueKind == JsonValueKind.Array)
        {
            var names = new List<string>();
            Uri? avatarUri = null;
            foreach (var author in authorsElement.EnumerateArray())
            {
                if (author.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var name = GetJsonString(author, "name")?.Trim();
                if (!string.IsNullOrWhiteSpace(name))
                {
                    names.Add(name);
                }

                avatarUri ??= ParseUri(GetJsonString(author, "avatar"), sourceUri);
            }

            if (names.Count > 0 || avatarUri is not null)
            {
                return new JsonAuthors(true, string.Join(", ", names), avatarUri);
            }

            return new JsonAuthors(false, string.Empty, null);
        }

        if (container.TryGetProperty("author", out var authorElement) &&
            authorElement.ValueKind == JsonValueKind.Object)
        {
            var name = GetJsonString(authorElement, "name")?.Trim() ?? string.Empty;
            var avatarUri = ParseUri(GetJsonString(authorElement, "avatar"), sourceUri);
            if (!string.IsNullOrWhiteSpace(name) || avatarUri is not null)
            {
                return new JsonAuthors(true, name, avatarUri);
            }
        }

        return new JsonAuthors(false, string.Empty, null);
    }

    private static string PreparePlainTextContent(string value)
    {
        const int maximumLength = 200_000;
        var text = value.Length <= maximumLength
            ? value.Trim()
            : string.Concat(value.AsSpan(0, maximumLength), "…").Trim();
        return ArticleContentParser.ContainsHtmlMarkup(text)
            ? $"<div class=\"plain-text\">{WebUtility.HtmlEncode(text)}</div>"
            : text;
    }

    private static string? GetJsonString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static string? GetJsonId(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var property))
        {
            return null;
        }

        return property.ValueKind switch
        {
            JsonValueKind.String => property.GetString(),
            JsonValueKind.Number => property.GetRawText(),
            _ => null
        };
    }

    private static async Task<(byte? FirstByte, Stream Stream, bool OwnsStream)> PeekFirstContentByteAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[MaximumPeekBytes];
        var totalRead = 0;
        var initialPosition = stream.CanSeek ? stream.Position : 0;

        byte? firstContentByte = null;
        var index = 0;
        var bomChecked = false;

        while (totalRead < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), cancellationToken);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
            if (!bomChecked && totalRead >= 3)
            {
                bomChecked = true;
                if (buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
                {
                    index = 3;
                }
            }

            while (index < totalRead)
            {
                var current = buffer[index];
                if (current is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
                {
                    index++;
                    continue;
                }

                if (!bomChecked && current == 0xEF && totalRead < 3)
                {
                    break;
                }

                firstContentByte = current;
                break;
            }

            if (firstContentByte is not null)
            {
                break;
            }
        }

        if (firstContentByte is null && index < totalRead)
        {
            while (index < totalRead)
            {
                var current = buffer[index];
                if (current is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
                {
                    index++;
                    continue;
                }

                firstContentByte = current;
                break;
            }
        }

        if (stream.CanSeek)
        {
            stream.Position = initialPosition;
            return (firstContentByte, stream, false);
        }

        return (firstContentByte, new PrefixedStream(buffer, totalRead, stream), true);
    }

    private readonly record struct JsonAuthors(bool HasValue, string Name, Uri? AvatarUri);

    private sealed class PrefixedStream(byte[] prefix, int prefixLength, Stream inner) : Stream
    {
        private int _prefixOffset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_prefixOffset < prefixLength)
            {
                var copy = Math.Min(count, prefixLength - _prefixOffset);
                Buffer.BlockCopy(prefix, _prefixOffset, buffer, offset, copy);
                _prefixOffset += copy;
                return copy;
            }

            return inner.Read(buffer, offset, count);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_prefixOffset < prefixLength)
            {
                var copy = Math.Min(buffer.Length, prefixLength - _prefixOffset);
                prefix.AsMemory(_prefixOffset, copy).CopyTo(buffer);
                _prefixOffset += copy;
                return ValueTask.FromResult(copy);
            }

            return inner.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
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
