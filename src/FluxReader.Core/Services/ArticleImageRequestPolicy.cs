namespace FluxReader.Core.Services;

public static class ArticleImageRequestPolicy
{
    public static string? GetReferer(Uri? articleUri, Uri? imageUri)
    {
        if (!HttpUri.IsHttp(articleUri) || !HttpUri.IsHttp(imageUri) ||
            (articleUri!.Scheme == Uri.UriSchemeHttps && imageUri!.Scheme == Uri.UriSchemeHttp))
        {
            return null;
        }

        // Only send the origin, never article paths, query tokens, or credentials.
        return articleUri!.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped) + "/";
    }
}
