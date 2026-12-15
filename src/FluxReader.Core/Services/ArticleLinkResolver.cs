namespace FluxReader.Core.Services;

public sealed record OpenableArticleLink<T>(Uri Uri, IReadOnlyList<T> Items);

public static class ArticleLinkResolver
{
    public static bool TryGetOpenableLink(string? value, out Uri uri) =>
        HttpUri.TryCreate(value, out uri);

    public static IReadOnlyList<Uri> GetOpenableLinks(IEnumerable<string?> links)
    {
        ArgumentNullException.ThrowIfNull(links);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<Uri>();
        foreach (var link in links)
        {
            if (TryGetOpenableLink(link, out var uri) && seen.Add(uri.AbsoluteUri))
            {
                result.Add(uri);
            }
        }

        return result;
    }

    public static IReadOnlyList<OpenableArticleLink<T>> GroupByOpenableLink<T>(
        IEnumerable<T> items,
        Func<T, string?> linkSelector)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(linkSelector);

        var groupsByUri = new Dictionary<string, List<T>>(StringComparer.Ordinal);
        var orderedGroups = new List<(Uri Uri, List<T> Items)>();
        foreach (var item in items)
        {
            if (!TryGetOpenableLink(linkSelector(item), out var uri))
            {
                continue;
            }

            if (!groupsByUri.TryGetValue(uri.AbsoluteUri, out var group))
            {
                group = [];
                groupsByUri[uri.AbsoluteUri] = group;
                orderedGroups.Add((uri, group));
            }

            group.Add(item);
        }

        return orderedGroups
            .Select(entry => new OpenableArticleLink<T>(entry.Uri, entry.Items))
            .ToArray();
    }
}
