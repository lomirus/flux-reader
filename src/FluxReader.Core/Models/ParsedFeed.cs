namespace FluxReader.Core.Models;

public sealed record ParsedFeed(
    string Title,
    Uri? SiteUri,
    Uri? IconUri,
    string Description,
    IReadOnlyList<ParsedArticle> Articles)
{
    public Uri? NextPageUri { get; init; }
    public Uri? PreviousArchiveUri { get; init; }
}
