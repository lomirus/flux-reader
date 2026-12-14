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
        Assert.IsTrue(result.SyncState!.CatchUpPending);
        Assert.AreEqual("checkpoint", result.SyncState.LatestEntryId);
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
        Assert.IsTrue(partial.SyncState!.CatchUpPending);
        Assert.AreEqual("checkpoint", partial.SyncState.LatestEntryId);

        requestedPages.Clear();
        var complete = await downloader.DownloadAsync(FeedUri, null, null, partial.SyncState);
        CollectionAssert.AreEqual(Enumerable.Range(1, 11).ToArray(), requestedPages);
        Assert.IsFalse(complete.SyncState!.CatchUpPending);
        Assert.AreEqual("entry-1", complete.SyncState.LatestEntryId);
    }

    [TestMethod]
    public async Task DownloadAsync_RefreshesHeadWithoutRepeatingAnExhaustedCatchUp()
    {
        var requests = new List<string>();
        using var client = new HttpClient(new FeedHandler(request =>
        {
            requests.Add(request.RequestUri!.PathAndQuery);
            return Rss("<atom:link rel='next' href='?page=2'/>", "newest");
        }));
        var downloader = new RssFeedDownloader(client, new RssFeedParser(key => key.ToString()));
        var state = new FeedSyncState(LatestEntryId: "checkpoint", CatchUpPending: true, PageBudget: 80, PageLimitReached: true);

        var result = await downloader.DownloadAsync(FeedUri, null, null, state);

        CollectionAssert.AreEqual(new[] { "/feed" }, requests);
        Assert.AreEqual(state, result.SyncState);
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
