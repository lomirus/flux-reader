using System.Net;
using System.Net.Http.Headers;
using FluxReader.Core.Models;

namespace FluxReader.Core.Services;

public sealed class RssFeedDownloader(HttpClient httpClient, RssFeedParser parser)
{
    private const int InitialPageBudget = 10;
    private const int MaximumPageBudget = 80;
    private const int MaximumCheckpointEntryIds = 50;

    public async Task<DownloadResult> DownloadAsync(
        Uri feedUri,
        string? etag,
        DateTimeOffset? lastModifiedAt,
        FeedSyncState? syncState = null,
        CancellationToken cancellationToken = default) =>
        await DownloadAsync(feedUri, etag, lastModifiedAt, syncState, hasKnownArticleAsync: null, cancellationToken);

    public async Task<DownloadResult> DownloadAsync(
        Uri feedUri,
        string? etag,
        DateTimeOffset? lastModifiedAt,
        FeedSyncState? syncState,
        Func<IReadOnlyCollection<string>, DateTimeOffset, CancellationToken, Task<bool>>? hasKnownArticleAsync,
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
        var (result, state, error, catchUpIncomplete) = feed.PreviousArchiveUri is not null || previous.PendingArchiveHead is not null
            ? await SyncArchivesAsync(feed, previous, visited, cancellationToken)
            : await SyncPagesAsync(feed, previous, visited, hasKnownArticleAsync, cancellationToken);

        return new DownloadResult(
            result,
            responseUri,
            response.Headers.ETag?.ToString(),
            response.Content.Headers.LastModified,
            state,
            error,
            catchUpIncomplete);
    }

    private async Task<(ParsedFeed Feed, FeedSyncState State, Exception? Error, bool CatchUpIncomplete)> SyncPagesAsync(
        ParsedFeed feed,
        FeedSyncState previous,
        HashSet<Uri> visited,
        Func<IReadOnlyCollection<string>, DateTimeOffset, CancellationToken, Task<bool>>? hasKnownArticleAsync,
        CancellationToken cancellationToken)
    {
        var checkpointIds = GetCheckpointEntryIds(previous);
        var headEntryIds = GetHeadEntryIds(feed);
        var hasPagination = feed.NextPageUri is not null || checkpointIds.Count > 0;
        var nextState = hasPagination && headEntryIds.Length > 0
            ? new FeedSyncState(LatestEntryId: headEntryIds[0], CheckpointEntryIds: headEntryIds)
            : hasPagination
                ? new FeedSyncState(LatestEntryId: previous.LatestEntryId, CheckpointEntryIds: previous.CheckpointEntryIds)
                : new FeedSyncState();
        if (checkpointIds.Count == 0)
        {
            return (feed, nextState, null, false);
        }

        DateTimeOffset? catchUpStartedAt = previous switch
        {
            { CatchUpStartedAt: { } startedAt } => startedAt,
            { CatchUpPending: true } => null,
            _ => DateTimeOffset.UtcNow
        };
        if (await ContainsBoundaryAsync(feed, checkpointIds, catchUpStartedAt, hasKnownArticleAsync, cancellationToken))
        {
            return (feed, nextState, null, false);
        }

        // Page numbers can shift while offline. Retry from the head with a larger budget instead of resuming at a stale URL.
        var pageBudget = Math.Clamp(previous.PageBudget, InitialPageBudget, MaximumPageBudget);
        var scan = await ReadPagesAsync(
            feed, feed.NextPageUri, visited, pageBudget,
            page => page.NextPageUri,
            (page, token) => ContainsBoundaryAsync(page, checkpointIds, catchUpStartedAt, hasKnownArticleAsync, token),
            stopBeforeUri: null, cancellationToken);
        if (scan.ReachedBoundary)
        {
            return (scan.Feed, nextState, null, false);
        }

        if (scan.Error is not null)
        {
            var retryAfterError = previous with
            {
                CatchUpPending = true,
                PageBudget = pageBudget,
                CatchUpStartedAt = catchUpStartedAt
            };
            return (scan.Feed, retryAfterError, scan.Error, false);
        }

        if (scan.NextUri is not null && pageBudget < MaximumPageBudget)
        {
            var retryWithLargerBudget = previous with
            {
                CatchUpPending = true,
                PageBudget = Math.Min(pageBudget * 2, MaximumPageBudget),
                CatchUpStartedAt = catchUpStartedAt
            };
            return (scan.Feed, retryWithLargerBudget, null, false);
        }

        // Catch-up exhausted all reachable pages or hit the maximum budget without reconnecting to the old checkpoint.
        // Advance to the current head so future refreshes resume normal catch-up instead of staying stuck permanently.
        return (scan.Feed, nextState, null, true);
    }

    private async Task<(ParsedFeed Feed, FeedSyncState State, Exception? Error, bool CatchUpIncomplete)> SyncArchivesAsync(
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
            page => page.PreviousArchiveUri, static (_, _) => Task.FromResult(false),
            previous.LatestArchiveUri, cancellationToken);
        if (scan.ReachedBoundary || (scan.Error is null && scan.NextUri is null))
        {
            var newArchivesPending = archiveHead is not null && archiveHead != pendingHead;
            var incomplete = !scan.ReachedBoundary && previous.LatestArchiveUri is not null;
            return (
                scan.Feed,
                new FeedSyncState(LatestArchiveUri: pendingHead, CatchUpPending: newArchivesPending),
                null,
                incomplete);
        }

        var state = previous with
        {
            CatchUpPending = true,
            PendingArchiveHead = pendingHead,
            NextArchiveUri = scan.NextUri
        };
        return (scan.Feed, state, scan.Error, false);
    }

    private async Task<PageScan> ReadPagesAsync(
        ParsedFeed feed,
        Uri? nextUri,
        HashSet<Uri> visited,
        int pageBudget,
        Func<ParsedFeed, Uri?> selectNext,
        Func<ParsedFeed, CancellationToken, Task<bool>> containsBoundaryAsync,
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

            if (await containsBoundaryAsync(olderFeed, cancellationToken))
            {
                return new PageScan(feed with { Articles = articles }, ReachedBoundary: true);
            }

            nextUri = selectNext(olderFeed);
        }

        return new PageScan(feed with { Articles = articles }, ReachedEnd: true);
    }

    private static HashSet<string> GetCheckpointEntryIds(FeedSyncState state)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (state.CheckpointEntryIds is not null)
        {
            foreach (var entryId in state.CheckpointEntryIds)
            {
                if (!string.IsNullOrEmpty(entryId))
                {
                    ids.Add(entryId);
                }
            }
        }

        if (!string.IsNullOrEmpty(state.LatestEntryId))
        {
            ids.Add(state.LatestEntryId);
        }

        return ids;
    }

    private static string[] GetHeadEntryIds(ParsedFeed feed) =>
        feed.Articles
            .Select(article => article.ExternalId)
            .Where(id => !string.IsNullOrEmpty(id))
            .Distinct(StringComparer.Ordinal)
            .Take(MaximumCheckpointEntryIds)
            .ToArray();

    private static async Task<bool> ContainsBoundaryAsync(
        ParsedFeed feed,
        HashSet<string> checkpointIds,
        DateTimeOffset? catchUpStartedAt,
        Func<IReadOnlyCollection<string>, DateTimeOffset, CancellationToken, Task<bool>>? hasKnownArticleAsync,
        CancellationToken cancellationToken)
    {
        if (ContainsCheckpoint(feed, checkpointIds))
        {
            return true;
        }

        if (hasKnownArticleAsync is null || catchUpStartedAt is not { } cutoff || feed.Articles.Count == 0)
        {
            return false;
        }

        var articleIds = feed.Articles
            .Select(article => article.ExternalId)
            .Where(id => !string.IsNullOrEmpty(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return articleIds.Length > 0 &&
               await hasKnownArticleAsync(articleIds, cutoff, cancellationToken);
    }

    private static bool ContainsCheckpoint(ParsedFeed feed, HashSet<string> checkpointIds) =>
        feed.Articles.Any(article => checkpointIds.Contains(article.ExternalId));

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
        Exception? OlderPagesError = null,
        bool CatchUpIncomplete = false);
}
