using AngleSharp.Html.Parser;

namespace FluxReader.Core.Services;

public static class WebsiteIconParser
{
    public static IReadOnlyList<Uri> FindIconUris(string html, Uri pageUri)
    {
        ArgumentNullException.ThrowIfNull(html);
        ArgumentNullException.ThrowIfNull(pageUri);

        var document = new HtmlParser().ParseDocument(html);
        var baseUri = HttpUri.TryCreate(document.Head?.QuerySelector("base[href]")?.GetAttribute("href"), pageUri)
            ?? pageUri;
        var candidates = new List<IconCandidate>();
        var order = 0;

        foreach (var link in document.QuerySelectorAll("link[rel][href]"))
        {
            var relation = link.GetAttribute("rel");
            var href = link.GetAttribute("href");
            if (string.IsNullOrWhiteSpace(relation) || string.IsNullOrWhiteSpace(href))
            {
                continue;
            }

            var priority = GetRelationPriority(relation);
            if (priority is null || !HttpUri.TryCreate(href, baseUri, out var iconUri))
            {
                continue;
            }

            candidates.Add(new IconCandidate(
                iconUri,
                priority.Value,
                GetSizeScore(link.GetAttribute("sizes")),
                order++));
        }

        return candidates
            .OrderBy(candidate => candidate.RelationPriority)
            .ThenByDescending(candidate => candidate.SizeScore)
            .ThenBy(candidate => candidate.Order)
            .Select(candidate => candidate.Uri)
            .Distinct()
            .ToArray();
    }

    private static int? GetRelationPriority(string relation)
    {
        var tokens = relation.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Any(token => token.Equals("icon", StringComparison.OrdinalIgnoreCase)))
        {
            return 0;
        }

        if (tokens.Any(token =>
                token.Equals("apple-touch-icon", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("apple-touch-icon-precomposed", StringComparison.OrdinalIgnoreCase)))
        {
            return 1;
        }

        return tokens.Any(token => token.Equals("mask-icon", StringComparison.OrdinalIgnoreCase)) ? 2 : null;
    }

    private static int GetSizeScore(string? sizes)
    {
        if (string.IsNullOrWhiteSpace(sizes))
        {
            return 0;
        }

        if (sizes.Trim().Equals("any", StringComparison.OrdinalIgnoreCase))
        {
            return int.MaxValue;
        }

        var largest = 0;
        foreach (var size in sizes.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var dimensions = size.Split('x', 2, StringSplitOptions.TrimEntries);
            if (dimensions.Length == 2 &&
                int.TryParse(dimensions[0], out var width) &&
                int.TryParse(dimensions[1], out var height))
            {
                largest = Math.Max(largest, Math.Min(width, height));
            }
        }

        return largest;
    }

    private sealed record IconCandidate(Uri Uri, int RelationPriority, int SizeScore, int Order);
}
