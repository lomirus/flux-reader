using FluxReader.Core.Services;

namespace FluxReader.Core.Tests;

[TestClass]
public sealed class ArticleLinkResolverTests
{
    [TestMethod]
    public void TryGetOpenableLink_AcceptsTrimmedHttpAndHttpsUris()
    {
        Assert.IsTrue(ArticleLinkResolver.TryGetOpenableLink("  https://example.com/a ", out var httpsUri));
        Assert.AreEqual("https://example.com/a", httpsUri.AbsoluteUri);

        Assert.IsTrue(ArticleLinkResolver.TryGetOpenableLink("http://example.com/b", out var httpUri));
        Assert.AreEqual("http://example.com/b", httpUri.AbsoluteUri);
    }

    [TestMethod]
    public void TryGetOpenableLink_RejectsEmptyRelativeAndNonHttpUris()
    {
        Assert.IsFalse(ArticleLinkResolver.TryGetOpenableLink(null, out _));
        Assert.IsFalse(ArticleLinkResolver.TryGetOpenableLink("   ", out _));
        Assert.IsFalse(ArticleLinkResolver.TryGetOpenableLink("/relative/path", out _));
        Assert.IsFalse(ArticleLinkResolver.TryGetOpenableLink("file:///C:/Windows/win.ini", out _));
        Assert.IsFalse(ArticleLinkResolver.TryGetOpenableLink("javascript:alert(1)", out _));
        Assert.IsFalse(ArticleLinkResolver.TryGetOpenableLink("mailto:test@example.com", out _));
    }

    [TestMethod]
    public void GetOpenableLinks_PreservesOrderFiltersInvalidAndDeduplicates()
    {
        var links = ArticleLinkResolver.GetOpenableLinks(
        [
            "https://example.com/1",
            null,
            "",
            "file:///C:/test.txt",
            " https://example.com/2 ",
            "https://example.com/1",
            "http://example.com/3",
            "https://EXAMPLE.com/2"
        ]);

        CollectionAssert.AreEqual(
            new[]
            {
                "https://example.com/1",
                "https://example.com/2",
                "http://example.com/3"
            },
            links.Select(uri => uri.AbsoluteUri).ToArray());
    }

    [TestMethod]
    public void GetOpenableLinks_ReturnsEmptyWhenNoValidLinks()
    {
        var links = ArticleLinkResolver.GetOpenableLinks([null, "", "not-a-uri", "mailto:a@b.com"]);

        Assert.IsEmpty(links);
    }

    [TestMethod]
    public void GroupByOpenableLink_PreservesOrderFiltersInvalidAndGroupsDuplicates()
    {
        var articles = new[]
        {
            (Id: 1, Link: (string?)"https://example.com/1"),
            (Id: 2, Link: (string?)null),
            (Id: 3, Link: (string?)""),
            (Id: 4, Link: (string?)"file:///C:/test.txt"),
            (Id: 5, Link: (string?)" https://example.com/2 "),
            (Id: 6, Link: (string?)"https://example.com/1"),
            (Id: 7, Link: (string?)"http://example.com/3"),
            (Id: 8, Link: (string?)"https://EXAMPLE.com/2")
        };

        var groups = ArticleLinkResolver.GroupByOpenableLink(articles, article => article.Link);

        Assert.HasCount(3, groups);
        Assert.AreEqual("https://example.com/1", groups[0].Uri.AbsoluteUri);
        CollectionAssert.AreEqual(new[] { 1, 6 }, groups[0].Items.Select(article => article.Id).ToArray());
        Assert.AreEqual("https://example.com/2", groups[1].Uri.AbsoluteUri);
        CollectionAssert.AreEqual(new[] { 5, 8 }, groups[1].Items.Select(article => article.Id).ToArray());
        Assert.AreEqual("http://example.com/3", groups[2].Uri.AbsoluteUri);
        CollectionAssert.AreEqual(new[] { 7 }, groups[2].Items.Select(article => article.Id).ToArray());
    }

    [TestMethod]
    public void GroupByOpenableLink_ReturnsEmptyWhenNoValidLinks()
    {
        var articles = new[]
        {
            (Id: 1, Link: (string?)null),
            (Id: 2, Link: (string?)""),
            (Id: 3, Link: (string?)"mailto:a@b.com")
        };

        var groups = ArticleLinkResolver.GroupByOpenableLink(articles, article => article.Link);

        Assert.IsEmpty(groups);
    }
}
