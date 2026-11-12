using System.Net;
using System.Net.Http.Headers;
using System.Text;
using FluxReader.Core.Models;
using FluxReader.Core.Services;
using FluxReader.Data;
using FluxReader.Models;

namespace FluxReader.Services;

public sealed class RssRefreshService : IDisposable
{
    private const int MaximumWebsiteHtmlCharacters = 1_000_000;
    private readonly HttpClient _httpClient;
    private readonly FeedIconCache _iconCache;
    private readonly LocalizationService _localization;
    private readonly RssFeedDownloader _feedDownloader;
    private readonly RssRepository _repository;
    private readonly RequestTimeoutHandler _timeoutHandler;

    public RssRefreshService(
        RssRepository repository,
        LocalizationService localization,
        string iconCacheDirectory,
        IWebProxy proxy)
    {
        _repository = repository;
        _localization = localization;
        var parser = new RssFeedParser(key => _localization.GetString(key switch
        {
            RssParserString.EmptyContent => "FeedContentEmpty",
            RssParserString.ParseFailed => "FeedParseFailed",
            RssParserString.InvalidFormat => "InvalidFeedFormat",
            RssParserString.MissingRssChannel => "MissingRssChannel",
            RssParserString.UntitledArticle => "UntitledArticle",
            _ => throw new ArgumentOutOfRangeException(nameof(key), key, null)
        }));
        _timeoutHandler = new RequestTimeoutHandler(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 8,
            Proxy = proxy,
            UseProxy = true
        }, SettingsService.DefaultRequestTimeoutSeconds);
        _httpClient = new HttpClient(_timeoutHandler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        var applicationVersion = typeof(RssRefreshService).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd($"FluxReader/{applicationVersion} (+Windows 11 RSS Reader)");
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/atom+xml"));
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/rss+xml"));
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/xml", 0.9));
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/xml", 0.8));
        _feedDownloader = new RssFeedDownloader(_httpClient, parser);
        _iconCache = new FeedIconCache(_httpClient, iconCacheDirectory);
    }

    public int RequestTimeoutSeconds
    {
        get => _timeoutHandler.TimeoutSeconds;
        set => _timeoutHandler.TimeoutSeconds = value;
    }

    public async Task<Feed> AddFeedAsync(
        Uri feedUri,
        long? groupId,
        CancellationToken cancellationToken = default)
    {
        EnsureSupportedUri(feedUri);
        var download = await DownloadAsync(feedUri, null, null, null, null, null, cancellationToken);
        if (download.ParsedFeed is null)
        {
            throw new InvalidOperationException(_localization.GetString("EmptyFeedResponse"));
        }

        var feed = await _repository.AddFeedAsync(
            feedUri,
            download.ParsedFeed,
            download.ETag,
            download.LastModifiedAt,
            groupId,
            download.SyncState,
            cancellationToken);
        feed.LastRefreshError = download.OlderPagesError?.Message;
        return feed;
    }

    public async Task<FeedRefreshResult> RefreshAsync(Feed feed, CancellationToken cancellationToken = default)
    {
        var feedUri = new Uri(feed.Url);
        var download = await DownloadAsync(
            feedUri,
            feed.ETag,
            feed.LastModifiedAt,
            TryCreateIconUri(feed.IconUrl),
            TryCreateHttpUri(feed.SiteUrl),
            feed.SyncState,
            cancellationToken);

        if (download.NotModified)
        {
            var iconUrl = download.IconUri?.AbsoluteUri ?? string.Empty;
            await _repository.TouchFeedAsync(feed.Id, iconUrl, cancellationToken);
            return new FeedRefreshResult(
                iconUrl,
                Array.Empty<InsertedArticle>(),
                true);
        }

        var parsedFeed = download.ParsedFeed
                         ?? throw new InvalidOperationException(_localization.GetString("EmptyFeedResponse"));
        var insertedArticles = await _repository.UpdateFeedAsync(
            feed,
            parsedFeed,
            download.ETag,
            download.LastModifiedAt,
            download.SyncState,
            cancellationToken);

        return new FeedRefreshResult(
            parsedFeed.IconUri?.AbsoluteUri ?? string.Empty,
            insertedArticles,
            false,
            download.OlderPagesError);
    }

    public void Dispose() => _httpClient.Dispose();

    private async Task<FeedDownload> DownloadAsync(
        Uri uri,
        string? etag,
        DateTimeOffset? lastModifiedAt,
        Uri? existingIconUri,
        Uri? existingSiteUri,
        FeedSyncState? syncState,
        CancellationToken cancellationToken)
    {
        var download = await _feedDownloader.DownloadAsync(uri, etag, lastModifiedAt, syncState, cancellationToken);
        if (download.Feed is not { } parsedFeed)
        {
            var notModifiedIconUri = await ResolveFeedIconAsync(
                null,
                existingIconUri,
                existingSiteUri ?? download.ResponseUri,
                cancellationToken);
            return new FeedDownload(null, etag, lastModifiedAt, true, notModifiedIconUri, download.SyncState);
        }

        var siteUri = parsedFeed.SiteUri ?? download.ResponseUri;
        var iconUri = await ResolveFeedIconAsync(
            parsedFeed.IconUri,
            existingIconUri,
            siteUri,
            cancellationToken);
        parsedFeed = parsedFeed with { IconUri = iconUri };
        var olderPagesError = download.OlderPagesError;
        if (olderPagesError is null && download.SyncState is { CatchUpPending: true })
        {
            olderPagesError = new InvalidOperationException(_localization.GetString("FeedCatchUpIncomplete"));
        }

        return new FeedDownload(
            parsedFeed,
            download.ETag,
            download.LastModifiedAt,
            false,
            iconUri,
            download.SyncState,
            olderPagesError);
    }

    private async Task<Uri?> ResolveFeedIconAsync(
        Uri? parsedIconUri,
        Uri? existingIconUri,
        Uri siteUri,
        CancellationToken cancellationToken)
    {
        foreach (var sourceUri in new[] { parsedIconUri, existingIconUri }.OfType<Uri>().Distinct())
        {
            var cachedUri = await TryCacheIconAsync(sourceUri, siteUri, cancellationToken);
            if (cachedUri is not null)
            {
                return cachedUri;
            }
        }

        return await DiscoverWebsiteIconAsync(siteUri, cancellationToken);
    }

    private async Task<Uri?> DiscoverWebsiteIconAsync(Uri siteUri, CancellationToken cancellationToken)
    {
        var defaultIconUri = CreateDefaultIconUri(siteUri);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, siteUri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));
            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            if (!response.IsSuccessStatusCode ||
                response.Content.Headers.ContentLength > MaximumWebsiteHtmlCharacters * 4)
            {
                return await TryCacheIconAsync(defaultIconUri, siteUri, cancellationToken);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
            var html = await ReadLimitedAsync(reader, cancellationToken);
            var finalPageUri = response.RequestMessage?.RequestUri ?? siteUri;
            var candidates = WebsiteIconParser.FindIconUris(html, finalPageUri)
                .Append(CreateDefaultIconUri(finalPageUri))
                .Distinct();
            foreach (var candidate in candidates)
            {
                var cachedUri = await TryCacheIconAsync(candidate, finalPageUri, cancellationToken);
                if (cachedUri is not null)
                {
                    return cachedUri;
                }
            }

            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidOperationException)
        {
        }

        return await TryCacheIconAsync(defaultIconUri, siteUri, cancellationToken);
    }

    private async Task<Uri?> TryCacheIconAsync(
        Uri sourceUri,
        Uri siteUri,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _iconCache.GetAsync(sourceUri, siteUri, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception exception) when (exception is
                                           HttpRequestException or
                                           IOException or
                                           InvalidDataException or
                                           InvalidOperationException or
                                           UnauthorizedAccessException or
                                           System.Runtime.InteropServices.COMException or
                                           System.Xml.XmlException)
        {
            return null;
        }
    }

    private static async Task<string> ReadLimitedAsync(
        StreamReader reader,
        CancellationToken cancellationToken)
    {
        var html = new StringBuilder();
        var buffer = new char[8_192];
        while (html.Length < MaximumWebsiteHtmlCharacters)
        {
            var remaining = Math.Min(buffer.Length, MaximumWebsiteHtmlCharacters - html.Length);
            var read = await reader.ReadAsync(buffer.AsMemory(0, remaining), cancellationToken);
            if (read == 0)
            {
                break;
            }

            html.Append(buffer, 0, read);
        }

        return html.ToString();
    }

    private static Uri CreateDefaultIconUri(Uri siteUri) =>
        new(siteUri.GetLeftPart(UriPartial.Authority) + "/favicon.ico", UriKind.Absolute);

    private static Uri? TryCreateHttpUri(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri
            : null;

    private static Uri? TryCreateIconUri(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps ||
         uri.Scheme == Uri.UriSchemeHttp ||
         uri.IsFile)
            ? uri
            : null;

    private void EnsureSupportedUri(Uri uri)
    {
        if (!uri.IsAbsoluteUri || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new ArgumentException(_localization.GetString("InvalidFeedAddress"), nameof(uri));
        }
    }

    private sealed record FeedDownload(
        ParsedFeed? ParsedFeed,
        string? ETag,
        DateTimeOffset? LastModifiedAt,
        bool NotModified,
        Uri? IconUri,
        FeedSyncState? SyncState,
        Exception? OlderPagesError = null);
}

public sealed record FeedRefreshResult(
    string FeedIconUrl,
    IReadOnlyList<InsertedArticle> NewArticles,
    bool NotModified,
    Exception? OlderPagesError = null);
