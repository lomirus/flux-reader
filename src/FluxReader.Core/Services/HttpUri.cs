namespace FluxReader.Core.Services;

public static class HttpUri
{
    public static bool IsHttp(Uri? uri) =>
        uri is { IsAbsoluteUri: true } &&
        (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    public static bool TryCreate(string? value, out Uri uri)
    {
        if (!string.IsNullOrWhiteSpace(value) &&
            Uri.TryCreate(value.Trim(), UriKind.Absolute, out var candidate) &&
            IsHttp(candidate))
        {
            uri = candidate;
            return true;
        }

        uri = null!;
        return false;
    }

    public static bool TryCreate(string? value, Uri? baseUri, out Uri uri)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            uri = null!;
            return false;
        }

        var trimmed = value.Trim();
        var success = baseUri is null
            ? Uri.TryCreate(trimmed, UriKind.Absolute, out var candidate)
            : Uri.TryCreate(baseUri, trimmed, out candidate);
        if (success && IsHttp(candidate))
        {
            uri = candidate!;
            return true;
        }

        uri = null!;
        return false;
    }

    public static Uri? TryCreate(string? value) =>
        TryCreate(value, out var uri) ? uri : null;

    public static Uri? TryCreate(string? value, Uri? baseUri) =>
        TryCreate(value, baseUri, out var uri) ? uri : null;
}
