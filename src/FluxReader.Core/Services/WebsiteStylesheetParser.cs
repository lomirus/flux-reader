using AngleSharp.Html.Parser;

namespace FluxReader.Core.Services;

public sealed record WebsiteStylesheetReference(Uri Uri, string Media);

public static class WebsiteStylesheetParser
{
    public static IReadOnlyList<WebsiteStylesheetReference> FindStylesheets(
        string html,
        Uri pageUri)
    {
        ArgumentNullException.ThrowIfNull(html);
        ArgumentNullException.ThrowIfNull(pageUri);

        var document = new HtmlParser().ParseDocument(html);
        var baseUri = HttpUri.TryCreate(document.Head?.QuerySelector("base[href]")?.GetAttribute("href"), pageUri)
            ?? pageUri;
        var stylesheets = new List<WebsiteStylesheetReference>();

        foreach (var link in document.QuerySelectorAll("link[rel][href]"))
        {
            var relationTokens = link.GetAttribute("rel")
                ?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                ?? [];
            if (!relationTokens.Any(token => token.Equals("stylesheet", StringComparison.OrdinalIgnoreCase)) ||
                relationTokens.Any(token => token.Equals("alternate", StringComparison.OrdinalIgnoreCase)) ||
                link.HasAttribute("disabled"))
            {
                continue;
            }

            var type = link.GetAttribute("type");
            if (!string.IsNullOrWhiteSpace(type) &&
                !type.Equals("text/css", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var href = link.GetAttribute("href");
            if (!HttpUri.TryCreate(href, baseUri, out var stylesheetUri))
            {
                continue;
            }

            var stylesheet = new WebsiteStylesheetReference(
                stylesheetUri,
                link.GetAttribute("media")?.Trim() ?? string.Empty);
            if (!stylesheets.Contains(stylesheet))
            {
                stylesheets.Add(stylesheet);
            }
        }

        return stylesheets;
    }
}
