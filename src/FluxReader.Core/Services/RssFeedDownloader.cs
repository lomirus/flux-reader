using System.Net;
using System.Net.Http.Headers;
using FluxReader.Core.Models;

namespace FluxReader.Core.Services;

public sealed class RssFeedDownloader(HttpClient httpClient, RssFeedParser parser)
{
    private const int InitialPageBudget = 10;
    private const int MaximumPageBudget = 80;

    public async Task<DownloadResult> DownloadAsync(
        Uri feedUri,
        string? etag,
        DateTimeOffset? lastModifiedAt,
        FeedSyncState? syncState = null,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, feedUri);
        if (syncState is { CatchUpPending: false })
        {
            if (EntityTagHeaderValue.TryParse(etag, out var parsedTag))
            {
                request.Headers.IfNoneMatch.Add(parsedTag);
            }

            request.Headers.IfModifiedSince = lastModifiedAt;
        }

        using var response = await SendAsync(request, cancellationToken);
        var responseUri = response.RequestMessage?.RequestUri ?? feedUri;
        if (response.StatusCode == HttpStatusCode.NotModified)
        {
            return new DownloadResult(null, responseUri, etag, lastModifiedAt, syncState);
        }

        var feed = await ParseAsync(response, responseUri, cancellationToken);
        var visited = new HashSet<Uri> { WithoutFragment(feedUri), WithoutFragment(responseUri) };
        var previous = syncState ?? new FeedSyncState();
        var (result, state, error) = feed.PreviousArchiveUri is not null || previous.PendingArchiveHead is not null
            ? await SyncArchivesAsync(feed, previous, visited, cancellationToken)
            : await SyncPagesAsync(feed, previous, visited, cancellationToken);

        return new DownloadResult(result, responseUri, response.Headers.ETag?.ToString(), response.Content.Headers.LastModified, state, error);
    }

    private async Task<(ParsedFeed Feed, FeedSyncState State, Exception? Error)> SyncPagesAsync(
        ParsedFeed feed,
        FeedSyncState previous,
        HashSet<Uri> visited,
        CancellationToken cancellationToken)
    {
        var previousEntryId = previous.LatestEntryId;
        var latestEntryId = feed.Articles.FirstOrDefault()?.ExternalId ?? previousEntryId;
        var nextState = new FeedSyncState(LatestEntryId: feed.NextPageUri is not null || previousEntryId is not null ? latestEntryId : null);
        if (previousEntryId is null || ContainsEntry(feed, previousEntryId))
        {
            return (feed, nextState, null);
        }

        if (previous.PageLimitReached)
        {
            return (feed, previous, null);
        }

        // Page numbers can shift while offline. Retry from the head with a larger budget instead of resuming at a stale URL.
        var pageBudget = Math.Clamp(previous.PageBudget, InitialPageBudget, MaximumPageBudget);
        var scan = await ReadPagesAsync(
            feed, feed.NextPageUri, visited, pageBudget,
            page => page.NextPageUri, page => ContainsEntry(page, previousEntryId),
            stopBeforeUri: null, cancellationToken);
        if (scan.ReachedBoundary)
        {
            return (scan.Feed, nextState, null);
        }

        var hitBudget = scan.Error is null && scan.NextUri is not null;
        var retryBudget = hitBudget
            ? Math.Min(pageBudget * 2, MaximumPageBudget)
            : pageBudget;
        var pending = previous with
        {
            CatchUpPending = true,
            PageBudget = retryBudget,
            PageLimitReached = hitBudget && pageBudget == MaximumPageBudget
        };
        return (scan.Feed, pending, scan.Error);
    }

    private async Task<(ParsedFeed Feed, FeedSyncState State, Exception? Error)> SyncArchivesAsync(
        ParsedFeed feed,
        FeedSyncState previous,
        HashSet<Uri> visited,
        CancellationToken cancellationToken)
    {
        var archiveHead = feed.PreviousArchiveUri is { } uri ? WithoutFragment(uri) : null;
        var pendingHead = previous.PendingArchiveHead ?? archiveHead;
        var nextUri = previous.NextArchiveUri ?? pendingHead;
        var scan = await ReadPagesAsync(
            feed, nextUri, visited, InitialPageBudget,
            page => page.PreviousArchiveUri, page => false,
            previous.LatestArchiveUri, cancellationToken);
        if (scan.ReachedBoundary || (scan.ReachedEnd && previous.LatestArchiveUri is null))
        {
            var newArchivesPending = archiveHead is not null && archiveHead != pendingHead;
            return (scan.Feed, new FeedSyncState(LatestArchiveUri: pendingHead, CatchUpPending: newArchivesPending), null);
        }

        var state = previous with
        {
            CatchUpPending = true,
            PendingArchiveHead = pendingHead,
            NextArchiveUri = scan.NextUri
        };
        return (scan.Feed, state, scan.Error);
    }

    private async Task<PageScan> ReadPagesAsync(
        ParsedFeed feed,
        Uri? nextUri,
        HashSet<Uri> visited,
        int pageBudget,
        Func<ParsedFeed, Uri?> selectNext,
        Func<ParsedFeed, bool> containsBoundary,
        Uri? stopBeforeUri,
        CancellationToken cancellationToken)
    {
        var articles = feed.Articles.ToList();
        var articleIds = articles.Select(article => article.ExternalId).ToHashSet(StringComparer.Ordinal);
        for (var page = 1; nextUri is not null; page++)
        {
            var pageUri = WithoutFragment(nextUri);
            if (pageUri == stopBeforeUri)
            {
                return new PageScan(feed with { Articles = articles }, ReachedBoundary: true);
            }

            if (page >= pageBudget)
            {
                return new PageScan(feed with { Articles = articles }, NextUri: pageUri);
            }

            if (!visited.Add(pageUri))
            {
                return new PageScan(feed with { Articles = articles });
            }

            ParsedFeed olderFeed;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, pageUri);
                using var response = await SendAsync(request, cancellationToken);
                var actualUri = WithoutFragment(response.RequestMessage?.RequestUri ?? pageUri);
                if (actualUri == stopBeforeUri)
                {
                    return new PageScan(feed with { Articles = articles }, ReachedBoundary: true);
                }

                if (actualUri != pageUri && !visited.Add(actualUri))
                {
                    return new PageScan(feed with { Articles = articles });
                }

                olderFeed = await ParseAsync(response, actualUri, cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
                                              exception is HttpRequestException or IOException or RssParseException or OperationCanceledException)
            {
                return new PageScan(feed with { Articles = articles }, NextUri: pageUri, Error: exception);
            }

            foreach (var article in olderFeed.Articles)
            {
                if (articleIds.Add(article.ExternalId))
                {
                    articles.Add(article);
                }
            }

            if (containsBoundary(olderFeed))
            {
                return new PageScan(feed with { Articles = articles }, ReachedBoundary: true);
            }

            nextUri = selectNext(olderFeed);
        }

        return new PageScan(feed with { Articles = articles }, ReachedEnd: true);
    }

    private static bool ContainsEntry(ParsedFeed feed, string externalId) =>
        feed.Articles.Any(article => string.Equals(article.ExternalId, externalId, StringComparison.Ordinal));

    private Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

    private async Task<ParsedFeed> ParseAsync(HttpResponseMessage response, Uri uri, CancellationToken cancellationToken)
    {
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await parser.ParseAsync(stream, uri, cancellationToken);
    }

    private static Uri WithoutFragment(Uri uri) =>
        uri.Fragment.Length == 0 ? uri : new UriBuilder(uri) { Fragment = string.Empty }.Uri;

    private sealed record PageScan(
        ParsedFeed Feed,
        bool ReachedBoundary = false,
        bool ReachedEnd = false,
        Uri? NextUri = null,
        Exception? Error = null);

    public sealed record DownloadResult(
        ParsedFeed? Feed,
        Uri ResponseUri,
        string? ETag,
        DateTimeOffset? LastModifiedAt,
        FeedSyncState? SyncState,
        Exception? OlderPagesError = null);
}
