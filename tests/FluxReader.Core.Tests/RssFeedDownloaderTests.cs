using System.Net;
using System.Net.Http.Headers;
using FluxReader.Core.Models;
using FluxReader.Core.Services;

namespace FluxReader.Core.Tests;

[TestClass]
public sealed class RssFeedDownloaderTests
{
    private static readonly Uri FeedUri = new("https://example.com/feed");

    [TestMethod]
    public async Task DownloadAsync_FollowsRssPagesAfterOverlapAndStopsAtCycle()
    {
        var requests = new List<string>();
        using var client = new HttpClient(new FeedHandler(request =>
        {
            requests.Add(request.RequestUri!.PathAndQuery);
            return request.RequestUri.Query switch
            {
                "?page=2" => Rss("<atom:link rel='next' href='?page=3'/>", "shared"),
                "?page=3" => Rss("<atom:link rel='next' href='?page=2#feed'/>", "missed", "shared"),
                _ => Rss("<atom:link rel='next' href='?page=2'/>", "newest", "shared")
            };
        }));
        var downloader = new RssFeedDownloader(client, new RssFeedParser(key => key.ToString()));

        var result = await downloader.DownloadAsync(FeedUri, null, null, new FeedSyncState(LatestEntryId: "checkpoint"));

        CollectionAssert.AreEqual(new[] { "/feed", "/feed?page=2", "/feed?page=3" }, requests);
        CollectionAssert.AreEqual(new[] { "newest", "shared", "missed" }, result.Feed!.Articles.Select(article => article.ExternalId).ToArray());
        Assert.IsTrue(result.CatchUpIncomplete);
        Assert.IsFalse(result.SyncState!.CatchUpPending);
        Assert.AreEqual("newest", result.SyncState.LatestEntryId);
    }

    [TestMethod]
    public async Task DownloadAsync_FetchesOnlyUnprocessedAtomArchives()
    {
        const string etag = "\"same-head\"";
        var requestedPaths = new List<string>();
        using var client = new HttpClient(new FeedHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requestedPaths.Add(path);
            if (path == "/history/newer.atom")
            {
                return Rss("<atom:link rel='prev-archive' href='older.atom'/>", "missed");
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Headers = { ETag = EntityTagHeaderValue.Parse(etag) },
                Content = new StringContent("""
                    <feed xmlns="http://www.w3.org/2005/Atom" xml:base="/history/">
                      <title>Example</title>
                      <link rel="prev-archive" href="newer.atom" />
                      <entry><id>newest</id><title>Newest</title></entry>
                    </feed>
                    """)
            };
        }));
        var downloader = new RssFeedDownloader(client, new RssFeedParser(key => key.ToString()));

        var previous = new FeedSyncState(LatestArchiveUri: new Uri(FeedUri, "/history/older.atom"));
        var refreshed = await downloader.DownloadAsync(FeedUri, etag, null, previous);

        CollectionAssert.AreEqual(new[] { "/feed", "/history/newer.atom" }, requestedPaths);
        CollectionAssert.AreEqual(new[] { "newest", "missed" }, refreshed.Feed!.Articles.Select(article => article.ExternalId).ToArray());
        Assert.AreEqual(new Uri(FeedUri, "/history/newer.atom"), refreshed.SyncState!.LatestArchiveUri);
    }

    [TestMethod]
    public async Task DownloadAsync_ReturnsAvailableArticlesAndRetriesFailedOlderPage()
    {
        var olderPageReads = 0;
        using var client = new HttpClient(new FeedHandler(request =>
        {
            if (request.RequestUri!.Query.Length == 0)
            {
                return Rss("<atom:link rel='next' href='?page=2'/>", "newest");
            }

            return ++olderPageReads == 1
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : Rss(string.Empty, "older", "checkpoint");
        }));
        var downloader = new RssFeedDownloader(client, new RssFeedParser(key => key.ToString()));

        var partial = await downloader.DownloadAsync(FeedUri, null, null, new FeedSyncState(LatestEntryId: "checkpoint"));
        var retried = await downloader.DownloadAsync(FeedUri, partial.ETag, null, partial.SyncState);

        Assert.IsInstanceOfType<HttpRequestException>(partial.OlderPagesError);
        CollectionAssert.AreEqual(new[] { "newest" }, partial.Feed!.Articles.Select(article => article.ExternalId).ToArray());
        Assert.IsNull(retried.OlderPagesError);
        CollectionAssert.AreEqual(new[] { "newest", "older", "checkpoint" }, retried.Feed!.Articles.Select(article => article.ExternalId).ToArray());
        Assert.IsFalse(retried.SyncState!.CatchUpPending);
        Assert.AreEqual("newest", retried.SyncState.LatestEntryId);
    }

    [TestMethod]
    public async Task DownloadAsync_SendsValidatorsForKnownSinglePageFeed()
    {
        const string etag = "\"same-head\"";
        using var client = new HttpClient(new FeedHandler(request => request.Headers.IfNoneMatch.Count == 0
            ? Rss(string.Empty, "newest")
            : new HttpResponseMessage(HttpStatusCode.NotModified)));
        var downloader = new RssFeedDownloader(client, new RssFeedParser(key => key.ToString()));

        var initial = await downloader.DownloadAsync(FeedUri, etag, null);
        var refreshed = await downloader.DownloadAsync(FeedUri, etag, null, initial.SyncState);

        Assert.IsNotNull(initial.Feed);
        Assert.IsNull(refreshed.Feed);
    }

    [TestMethod]
    public async Task DownloadAsync_StopsOnHeadAfterReconnectingToSavedCheckpoint()
    {
        var requests = new List<string>();
        using var client = new HttpClient(new FeedHandler(request =>
        {
            requests.Add(request.RequestUri!.PathAndQuery);
            return Rss("<atom:link rel='next' href='?page=2'/>", "newest", "checkpoint");
        }));
        var downloader = new RssFeedDownloader(client, new RssFeedParser(key => key.ToString()));

        var result = await downloader.DownloadAsync(FeedUri, null, null, new FeedSyncState(LatestEntryId: "checkpoint"));

        CollectionAssert.AreEqual(new[] { "/feed" }, requests);
        Assert.AreEqual("newest", result.SyncState!.LatestEntryId);
        Assert.IsFalse(result.SyncState.CatchUpPending);
    }

    [TestMethod]
    public async Task DownloadAsync_ExpandsBudgetAfterAnIncompleteRunWithoutAdvancingCheckpoint()
    {
        var requestedPages = new List<int>();
        using var client = new HttpClient(new FeedHandler(request =>
        {
            var query = request.RequestUri!.Query;
            var page = query.Length == 0 ? 1 : int.Parse(query.AsSpan("?page=".Length), System.Globalization.CultureInfo.InvariantCulture);
            requestedPages.Add(page);
            return Rss($"<atom:link rel='next' href='?page={page + 1}'/>", page == 11 ? "checkpoint" : $"entry-{page}");
        }));
        var downloader = new RssFeedDownloader(client, new RssFeedParser(key => key.ToString()));

        var partial = await downloader.DownloadAsync(FeedUri, null, null, new FeedSyncState(LatestEntryId: "checkpoint"));
        CollectionAssert.AreEqual(Enumerable.Range(1, 10).ToArray(), requestedPages);
        Assert.IsFalse(partial.CatchUpIncomplete);
        Assert.IsTrue(partial.SyncState!.CatchUpPending);
        Assert.IsNotNull(partial.SyncState.CatchUpStartedAt);
        Assert.AreEqual("checkpoint", partial.SyncState.LatestEntryId);

        requestedPages.Clear();
        var complete = await downloader.DownloadAsync(FeedUri, null, null, partial.SyncState);
        CollectionAssert.AreEqual(Enumerable.Range(1, 11).ToArray(), requestedPages);
        Assert.IsFalse(complete.CatchUpIncomplete);
        Assert.IsFalse(complete.SyncState!.CatchUpPending);
        Assert.IsNull(complete.SyncState.CatchUpStartedAt);
        Assert.AreEqual("entry-1", complete.SyncState.LatestEntryId);
    }

    [TestMethod]
    public async Task DownloadAsync_ReconnectsUsingKnownArticleHistoryCutoffAcrossCatchUpPasses()
    {
        var requestedPages = new List<int>();
        var insertedArticles = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal)
        {
            ["older-db-entry"] = DateTimeOffset.UtcNow.AddHours(-1)
        };
        using var client = new HttpClient(new FeedHandler(request =>
        {
            var query = request.RequestUri!.Query;
            var page = query.Length == 0 ? 1 : int.Parse(query.AsSpan("?page=".Length), System.Globalization.CultureInfo.InvariantCulture);
            requestedPages.Add(page);
            return Rss($"<atom:link rel='next' href='?page={page + 1}'/>", page == 12 ? "older-db-entry" : $"entry-{page}");
        }));
        var downloader = new RssFeedDownloader(client, new RssFeedParser(key => key.ToString()));
        Task<bool> HasKnownArticleAsync(IReadOnlyCollection<string> ids, DateTimeOffset insertedBefore, CancellationToken _) =>
            Task.FromResult(ids.Any(id => insertedArticles.TryGetValue(id, out var insertedAt) && insertedAt < insertedBefore));

        var partial = await downloader.DownloadAsync(
            FeedUri,
            null,
            null,
            new FeedSyncState(LatestEntryId: "deleted-checkpoint", CheckpointEntryIds: ["deleted-checkpoint"]),
            HasKnownArticleAsync);

        CollectionAssert.AreEqual(Enumerable.Range(1, 10).ToArray(), requestedPages);
        Assert.IsFalse(partial.CatchUpIncomplete);
        Assert.IsTrue(partial.SyncState!.CatchUpPending);
        Assert.IsNotNull(partial.SyncState.CatchUpStartedAt);

        // Simulate Pass 1 committing pages 1..10 after CatchUpStartedAt.
        var committedAt = partial.SyncState.CatchUpStartedAt.Value.AddSeconds(1);
        foreach (var article in partial.Feed!.Articles)
        {
            insertedArticles[article.ExternalId] = committedAt;
        }

        requestedPages.Clear();
        var complete = await downloader.DownloadAsync(
            FeedUri,
            null,
            null,
            partial.SyncState,
            HasKnownArticleAsync);

        CollectionAssert.AreEqual(Enumerable.Range(1, 12).ToArray(), requestedPages);
        Assert.IsFalse(complete.CatchUpIncomplete);
        Assert.IsFalse(complete.SyncState!.CatchUpPending);
        Assert.IsNull(complete.SyncState.CatchUpStartedAt);
        Assert.AreEqual("entry-1", complete.SyncState.LatestEntryId);
    }

    [TestMethod]
    public async Task DownloadAsync_SkipsDbHistoryCutoffWhenLegacyPendingCatchUpHasNoStartTimestamp()
    {
        var requestedPages = new List<int>();
        var dbLookupCalled = false;
        using var client = new HttpClient(new FeedHandler(request =>
        {
            var query = request.RequestUri!.Query;
            var page = query.Length == 0 ? 1 : int.Parse(query.AsSpan("?page=".Length), System.Globalization.CultureInfo.InvariantCulture);
            requestedPages.Add(page);
            return page switch
            {
                1 => Rss("<atom:link rel='next' href='?page=2'/>", "already-saved-on-pass-1"),
                _ => Rss("<atom:link rel='next' href='?page=3'/>", "missed", "checkpoint")
            };
        }));
        var downloader = new RssFeedDownloader(client, new RssFeedParser(key => key.ToString()));
        Task<bool> HasKnownArticleAsync(IReadOnlyCollection<string> ids, DateTimeOffset _, CancellationToken __)
        {
            dbLookupCalled = true;
            return Task.FromResult(ids.Contains("already-saved-on-pass-1"));
        }

        var legacyPending = new FeedSyncState(LatestEntryId: "checkpoint", CatchUpPending: true, PageBudget: 20, CatchUpStartedAt: null);
        var result = await downloader.DownloadAsync(FeedUri, null, null, legacyPending, HasKnownArticleAsync);

        Assert.IsFalse(dbLookupCalled);
        CollectionAssert.AreEqual(new[] { 1, 2 }, requestedPages);
        CollectionAssert.AreEqual(new[] { "already-saved-on-pass-1", "missed", "checkpoint" }, result.Feed!.Articles.Select(article => article.ExternalId).ToArray());
        Assert.IsFalse(result.SyncState!.CatchUpPending);
        Assert.AreEqual("already-saved-on-pass-1", result.SyncState.LatestEntryId);
    }

    [TestMethod]
    public async Task DownloadAsync_ReconnectsWhenLatestEntryWasDeleted()
    {
        var requests = new List<string>();
        var refreshCount = 0;
        using var client = new HttpClient(new FeedHandler(request =>
        {
            requests.Add(request.RequestUri!.PathAndQuery);
            return refreshCount == 1
                ? Rss("<atom:link rel='next' href='?page=2'/>", "deleted-top", "retained")
                : Rss("<atom:link rel='next' href='?page=2'/>", "newest", "retained");
        }));
        var downloader = new RssFeedDownloader(client, new RssFeedParser(key => key.ToString()));

        refreshCount = 1;
        var initial = await downloader.DownloadAsync(FeedUri, null, null);
        Assert.AreEqual("deleted-top", initial.SyncState!.LatestEntryId);
        CollectionAssert.AreEqual(new[] { "deleted-top", "retained" }, initial.SyncState.CheckpointEntryIds!.ToArray());

        requests.Clear();
        refreshCount = 2;
        var refreshed = await downloader.DownloadAsync(FeedUri, null, null, initial.SyncState);

        CollectionAssert.AreEqual(new[] { "/feed" }, requests);
        Assert.IsFalse(refreshed.CatchUpIncomplete);
        Assert.IsFalse(refreshed.SyncState!.CatchUpPending);
        Assert.AreEqual("newest", refreshed.SyncState.LatestEntryId);
        CollectionAssert.AreEqual(new[] { "newest", "retained" }, refreshed.SyncState.CheckpointEntryIds!.ToArray());
    }

    [TestMethod]
    public async Task DownloadAsync_AdvancesCheckpointAfterExhaustingMaximumPageBudgetAndResumesCatchUp()
    {
        var requestedPages = new List<int>();
        var mode = 1;
        using var client = new HttpClient(new FeedHandler(request =>
        {
            var query = request.RequestUri!.Query;
            var page = query.Length == 0 ? 1 : int.Parse(query.AsSpan("?page=".Length), System.Globalization.CultureInfo.InvariantCulture);
            requestedPages.Add(page);
            if (mode == 1)
            {
                return Rss($"<atom:link rel='next' href='?page={page + 1}'/>", $"old-{page}");
            }

            return page switch
            {
                1 => Rss("<atom:link rel='next' href='?page=2'/>", "fresh-1"),
                _ => Rss("<atom:link rel='next' href='?page=3'/>", "fresh-2", "old-1")
            };
        }));
        var downloader = new RssFeedDownloader(client, new RssFeedParser(key => key.ToString()));
        var exhaustedState = new FeedSyncState(LatestEntryId: "vanished", CatchUpPending: true, PageBudget: 80);

        var exhausted = await downloader.DownloadAsync(FeedUri, null, null, exhaustedState);

        CollectionAssert.AreEqual(Enumerable.Range(1, 80).ToArray(), requestedPages);
        Assert.IsTrue(exhausted.CatchUpIncomplete);
        Assert.IsFalse(exhausted.SyncState!.CatchUpPending);
        Assert.AreEqual(0, exhausted.SyncState.PageBudget);
        Assert.AreEqual("old-1", exhausted.SyncState.LatestEntryId);

        requestedPages.Clear();
        mode = 2;
        var nextRefresh = await downloader.DownloadAsync(FeedUri, null, null, exhausted.SyncState);

        CollectionAssert.AreEqual(new[] { 1, 2 }, requestedPages);
        Assert.IsFalse(nextRefresh.CatchUpIncomplete);
        Assert.IsFalse(nextRefresh.SyncState!.CatchUpPending);
        Assert.AreEqual("fresh-1", nextRefresh.SyncState.LatestEntryId);
        CollectionAssert.AreEqual(new[] { "fresh-1", "fresh-2", "old-1" }, nextRefresh.Feed!.Articles.Select(article => article.ExternalId).ToArray());
    }

    [TestMethod]
    public async Task DownloadAsync_AdvancesCheckpointWhenReachingEndWithoutOldCheckpoint()
    {
        var requests = new List<string>();
        using var client = new HttpClient(new FeedHandler(request =>
        {
            requests.Add(request.RequestUri!.PathAndQuery);
            return request.RequestUri.Query switch
            {
                "?page=2" => Rss(string.Empty, "page-2"),
                _ => Rss("<atom:link rel='next' href='?page=2'/>", "page-1")
            };
        }));
        var downloader = new RssFeedDownloader(client, new RssFeedParser(key => key.ToString()));

        var result = await downloader.DownloadAsync(FeedUri, null, null, new FeedSyncState(LatestEntryId: "vanished"));

        CollectionAssert.AreEqual(new[] { "/feed", "/feed?page=2" }, requests);
        Assert.IsTrue(result.CatchUpIncomplete);
        Assert.IsFalse(result.SyncState!.CatchUpPending);
        Assert.AreEqual("page-1", result.SyncState.LatestEntryId);
    }

    [TestMethod]
    public async Task DownloadAsync_AdvancesArchiveStateWhenPreviousArchiveIsMissing()
    {
        var requestedPaths = new List<string>();
        using var client = new HttpClient(new FeedHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requestedPaths.Add(path);
            if (path == "/history/2026-02.atom")
            {
                return Rss("<atom:link rel='prev-archive' href='2026-01.atom'/>", "feb");
            }

            if (path == "/history/2026-01.atom")
            {
                return Rss(string.Empty, "jan");
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    <feed xmlns="http://www.w3.org/2005/Atom" xml:base="/history/">
                      <title>Example</title>
                      <link rel="prev-archive" href="2026-02.atom" />
                      <entry><id>mar</id><title>Mar</title></entry>
                    </feed>
                    """)
            };
        }));
        var downloader = new RssFeedDownloader(client, new RssFeedParser(key => key.ToString()));
        var previous = new FeedSyncState(LatestArchiveUri: new Uri(FeedUri, "/history/2025-11.atom"));

        var result = await downloader.DownloadAsync(FeedUri, null, null, previous);

        CollectionAssert.AreEqual(new[] { "/feed", "/history/2026-02.atom", "/history/2026-01.atom" }, requestedPaths);
        Assert.IsTrue(result.CatchUpIncomplete);
        Assert.IsFalse(result.SyncState!.CatchUpPending);
        Assert.AreEqual(new Uri(FeedUri, "/history/2026-02.atom"), result.SyncState.LatestArchiveUri);
    }

    [TestMethod]
    public async Task DownloadAsync_FollowsJsonFeedNextUrlUntilCheckpoint()
    {
        var requests = new List<string>();
        using var client = new HttpClient(new FeedHandler(request =>
        {
            requests.Add(request.RequestUri!.PathAndQuery);
            return request.RequestUri.Query switch
            {
                "?format=json&offset=2" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {
                          "version": "https://jsonfeed.org/version/1.1",
                          "title": "JSON Feed",
                          "items": [
                            { "id": "older", "title": "Older", "authors": [{ "name": "Bob", "avatar": "https://example.com/bob.jpg" }] },
                            { "id": "checkpoint", "title": "Checkpoint" }
                          ]
                        }
                        """)
                },
                _ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {
                          "version": "https://jsonfeed.org/version/1.1",
                          "title": "JSON Feed",
                          "next_url": "/feed?format=json&offset=2",
                          "items": [
                            { "id": "newest", "title": "Newest", "authors": [{ "name": "Alice", "avatar": "https://example.com/alice.jpg" }] }
                          ]
                        }
                        """)
                }
            };
        }));
        var downloader = new RssFeedDownloader(client, new RssFeedParser(key => key.ToString()));

        var result = await downloader.DownloadAsync(
            new Uri("https://example.com/feed?format=json"),
            null,
            null,
            new FeedSyncState(LatestEntryId: "checkpoint"));

        CollectionAssert.AreEqual(new[] { "/feed?format=json", "/feed?format=json&offset=2" }, requests);
        CollectionAssert.AreEqual(new[] { "newest", "older", "checkpoint" }, result.Feed!.Articles.Select(article => article.ExternalId).ToArray());
        Assert.AreEqual(new Uri("https://example.com/alice.jpg"), result.Feed.Articles[0].AuthorAvatarUri);
        Assert.AreEqual(new Uri("https://example.com/bob.jpg"), result.Feed.Articles[1].AuthorAvatarUri);
        Assert.IsFalse(result.SyncState!.CatchUpPending);
        Assert.AreEqual("newest", result.SyncState.LatestEntryId);
    }

    private static HttpResponseMessage Rss(string links, params string[] ids)
    {
        var items = string.Concat(ids.Select(id => $"<item><guid>{id}</guid><title>{id}</title></item>"));
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"""
                <rss xmlns:atom="http://www.w3.org/2005/Atom"><channel>
                  <title>Example</title>{links}{items}
                </channel></rss>
                """)
        };
    }

    private sealed class FeedHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
