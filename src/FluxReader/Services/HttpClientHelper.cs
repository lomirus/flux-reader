using System.Net;
using System.Text;
using FluxReader.Core.Services;

namespace FluxReader.Services;

internal static class HttpClientHelper
{
    public static (HttpClient Client, RequestTimeoutHandler TimeoutHandler) CreateClient(IWebProxy proxy)
    {
        var timeoutHandler = new RequestTimeoutHandler(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 8,
            Proxy = proxy,
            UseProxy = true
        }, SettingsService.DefaultRequestTimeoutSeconds);
        var httpClient = new HttpClient(timeoutHandler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        var applicationVersion = typeof(HttpClientHelper).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
            $"FluxReader/{applicationVersion} (+Windows 11 RSS Reader)");
        return (httpClient, timeoutHandler);
    }

    public static async Task<string> ReadLimitedAsync(
        StreamReader reader,
        int maximumCharacters,
        CancellationToken cancellationToken)
    {
        var html = new StringBuilder();
        var buffer = new char[8_192];
        while (html.Length < maximumCharacters)
        {
            var remaining = Math.Min(buffer.Length, maximumCharacters - html.Length);
            var read = await reader.ReadAsync(buffer.AsMemory(0, remaining), cancellationToken);
            if (read == 0)
            {
                break;
            }

            html.Append(buffer, 0, read);
        }

        return html.ToString();
    }
}
