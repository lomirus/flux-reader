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
}
