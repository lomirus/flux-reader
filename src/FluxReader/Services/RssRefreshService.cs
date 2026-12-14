using System.Net;
using System.Net.Http.Headers;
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
        (_httpClient, _timeoutHandler) = HttpClientHelper.CreateClient(proxy);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/feed+json"));
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/atom+xml"));
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/rss+xml"));
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/xml", 0.9));
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json", 0.8));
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
        var download = await DownloadAsync(feedId: null, feedUri, null, null, null, null, null, cancellationToken);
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
        var update = await DownloadFeedUpdateAsync(FeedRefreshSnapshot.FromFeed(feed), cancellationToken);
        return await CommitDownloadedFeedUpdateAsync(update, verifyPreviousRefresh: true, cancellationToken);
    }

    public async Task<DownloadedFeedUpdate> DownloadFeedUpdateAsync(
        FeedRefreshSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        var feedUri = new Uri(snapshot.Url);
        var download = await DownloadAsync(
            snapshot.FeedId,
            feedUri,
            snapshot.ETag,
            snapshot.LastModifiedAt,
            TryCreateIconUri(snapshot.IconUrl),
            HttpUri.TryCreate(snapshot.SiteUrl),
            snapshot.SyncState,
            cancellationToken);

        var downloadedAt = DateTimeOffset.UtcNow;
        if (download.NotModified)
        {
            return new DownloadedFeedUpdate(
                snapshot,
                ParsedFeed: null,
                download.ETag,
                download.LastModifiedAt,
                NotModified: true,
                download.IconUri?.AbsoluteUri ?? string.Empty,
                download.SyncState,
                downloadedAt,
                download.OlderPagesError);
        }

        var parsedFeed = download.ParsedFeed
                         ?? throw new InvalidOperationException(_localization.GetString("EmptyFeedResponse"));
        return new DownloadedFeedUpdate(
            snapshot,
            parsedFeed,
            download.ETag,
            download.LastModifiedAt,
            NotModified: false,
            parsedFeed.IconUri?.AbsoluteUri ?? string.Empty,
            download.SyncState,
            downloadedAt,
            download.OlderPagesError);
    }

    public async Task<FeedRefreshResult> CommitDownloadedFeedUpdateAsync(
        DownloadedFeedUpdate update,
        bool verifyPreviousRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (update.NotModified)
        {
            await _repository.TouchFeedAsync(
                update.Snapshot.FeedId,
                update.Snapshot.Url,
                update.IconUrl,
                update.DownloadedAt,
                cancellationToken);
            return new FeedRefreshResult(
                update.IconUrl,
                Array.Empty<InsertedArticle>(),
                update.OlderPagesError,
                HasPendingCatchUp: update.OlderPagesError is null && update.SyncState is { CatchUpPending: true });
        }

        var parsedFeed = update.ParsedFeed
                         ?? throw new InvalidOperationException(_localization.GetString("EmptyFeedResponse"));
        var insertedArticles = await _repository.UpdateFeedAsync(
            update.Snapshot.FeedId,
            update.Snapshot.Url,
            update.Snapshot.LastRefreshedAt,
            verifyPreviousRefresh,
            parsedFeed,
            update.ETag,
            update.LastModifiedAt,
            update.SyncState,
            update.DownloadedAt,
            cancellationToken);

        return new FeedRefreshResult(
            update.IconUrl,
            insertedArticles,
            update.OlderPagesError,
            HasPendingCatchUp: update.OlderPagesError is null && update.SyncState is { CatchUpPending: true });
    }

    public void Dispose() => _httpClient.Dispose();

    private async Task<FeedDownload> DownloadAsync(
        long? feedId,
        Uri uri,
        string? etag,
        DateTimeOffset? lastModifiedAt,
        Uri? existingIconUri,
        Uri? existingSiteUri,
        FeedSyncState? syncState,
        CancellationToken cancellationToken)
    {
        Func<IReadOnlyCollection<string>, DateTimeOffset, CancellationToken, Task<bool>>? hasKnownArticleAsync =
            feedId is { } id
                ? (externalIds, insertedBefore, token) =>
                    _repository.HasExistingArticleExternalIdAsync(id, externalIds, insertedBefore, token)
                : null;
        var download = await _feedDownloader.DownloadAsync(
            uri,
            etag,
            lastModifiedAt,
            syncState,
            hasKnownArticleAsync,
            cancellationToken);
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
        var articles = await ResolveArticleAuthorAvatarsAsync(
            parsedFeed.Articles,
            siteUri,
            cancellationToken);
        parsedFeed = parsedFeed with { IconUri = iconUri, Articles = articles };
        var olderPagesError = download.OlderPagesError;
        if (olderPagesError is null && download.CatchUpIncomplete)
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
            var html = await HttpClientHelper.ReadLimitedAsync(
                reader,
                MaximumWebsiteHtmlCharacters,
                cancellationToken);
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

    private async Task<IReadOnlyList<ParsedArticle>> ResolveArticleAuthorAvatarsAsync(
        IReadOnlyList<ParsedArticle> articles,
        Uri siteUri,
        CancellationToken cancellationToken)
    {
        var distinctAvatarUris = articles
            .Select(article => article.AuthorAvatarUri)
            .OfType<Uri>()
            .Distinct()
            .ToArray();
        if (distinctAvatarUris.Length == 0)
        {
            return articles;
        }

        var cachedPairs = await TaskConcurrency.WhenAllAsync(
            distinctAvatarUris,
            maximumConcurrency: 4,
            async (avatarUri, ct) => (Source: avatarUri, Cached: await TryCacheIconAsync(avatarUri, siteUri, ct)),
            cancellationToken);
        var cacheMap = cachedPairs.ToDictionary(pair => pair.Source, pair => pair.Cached);

        return articles
            .Select(article => article.AuthorAvatarUri is { } avatarUri
                ? article with { AuthorAvatarUri = cacheMap.GetValueOrDefault(avatarUri) }
                : article)
            .ToArray();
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

    private static Uri CreateDefaultIconUri(Uri siteUri) =>
        new(siteUri.GetLeftPart(UriPartial.Authority) + "/favicon.ico", UriKind.Absolute);

    private static Uri? TryCreateIconUri(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (HttpUri.IsHttp(uri) || uri.IsFile)
            ? uri
            : null;

    private void EnsureSupportedUri(Uri uri)
    {
        if (!HttpUri.IsHttp(uri))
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

public sealed record FeedRefreshSnapshot(
    long FeedId,
    string Url,
    string Title,
    string SiteUrl,
    string IconUrl,
    string? ETag,
    DateTimeOffset? LastModifiedAt,
    DateTimeOffset? LastRefreshedAt,
    FeedSyncState? SyncState,
    long? GroupId)
{
    public static FeedRefreshSnapshot FromFeed(Feed feed) =>
        new(
            feed.Id,
            feed.Url,
            feed.Title,
            feed.SiteUrl,
            feed.IconUrl,
            feed.ETag,
            feed.LastModifiedAt,
            feed.LastRefreshedAt,
            feed.SyncState,
            feed.GroupId);
}

public sealed record DownloadedFeedUpdate(
    FeedRefreshSnapshot Snapshot,
    ParsedFeed? ParsedFeed,
    string? ETag,
    DateTimeOffset? LastModifiedAt,
    bool NotModified,
    string IconUrl,
    FeedSyncState? SyncState,
    DateTimeOffset DownloadedAt,
    Exception? OlderPagesError = null);

public sealed record FeedRefreshResult(
    string FeedIconUrl,
    IReadOnlyList<InsertedArticle> NewArticles,
    Exception? OlderPagesError = null,
    bool HasPendingCatchUp = false);
