namespace FluxReader.Core.Services;

public static class ArticleLinkResolver
{
    public static bool TryGetOpenableLink(string? value, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(value) ||
            !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var resolvedUri) ||
            (resolvedUri.Scheme != Uri.UriSchemeHttp && resolvedUri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        uri = resolvedUri;
        return true;
    }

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
}
