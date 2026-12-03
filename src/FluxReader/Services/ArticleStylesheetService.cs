using System.Net;
using System.Net.Http.Headers;
using FluxReader.Core.Services;

namespace FluxReader.Services;

public sealed class ArticleStylesheetService : IDisposable
{
    private const int MaximumPageHtmlCharacters = 1_000_000;
    private const int MaximumStylesheetsPerPage = 32;
    private readonly Dictionary<Uri, IReadOnlyList<WebsiteStylesheetReference>> _cache = [];
    private readonly Lock _cacheLock = new();
    private readonly HttpClient _httpClient;
    private readonly RequestTimeoutHandler _timeoutHandler;

    public ArticleStylesheetService(IWebProxy proxy)
    {
        (_httpClient, _timeoutHandler) = HttpClientHelper.CreateClient(proxy);
        _httpClient.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("text/html"));
    }

    public int RequestTimeoutSeconds
    {
        get => _timeoutHandler.TimeoutSeconds;
        set => _timeoutHandler.TimeoutSeconds = value;
    }

    public async Task<IReadOnlyList<WebsiteStylesheetReference>> GetStylesheetsAsync(
        Uri pageUri,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pageUri);
        if (!HttpUri.IsHttp(pageUri))
        {
            return [];
        }

        lock (_cacheLock)
        {
            if (_cache.TryGetValue(pageUri, out var cachedStylesheets))
            {
                return cachedStylesheets;
            }
        }

        try
        {
            using var response = await _httpClient.GetAsync(
                pageUri,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            if (response.Content.Headers.ContentLength > MaximumPageHtmlCharacters * 4)
            {
                DiagnosticLog.Warning(
                    "article.stylesheets_discovery_skipped",
                    new
                    {
                        pageHost = pageUri.Host,
                        statusCode = (int)response.StatusCode,
                        reason = "response_too_large",
                        response.Content.Headers.ContentLength
                    });
                return [];
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
            var html = await HttpClientHelper.ReadLimitedAsync(
                reader,
                MaximumPageHtmlCharacters,
                cancellationToken);
            var finalPageUri = response.RequestMessage?.RequestUri ?? pageUri;
            var stylesheets = WebsiteStylesheetParser.FindStylesheets(html, finalPageUri)
                .Take(MaximumStylesheetsPerPage)
                .ToArray();

            lock (_cacheLock)
            {
                _cache[pageUri] = stylesheets;
                _cache[finalPageUri] = stylesheets;
            }

            DiagnosticLog.Information(
                "article.stylesheets_discovered",
                new
                {
                    pageHost = finalPageUri.Host,
                    statusCode = (int)response.StatusCode,
                    stylesheetCount = stylesheets.Length
                });
            return stylesheets;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return [];
        }
        catch (Exception exception) when (exception is
                                           HttpRequestException or
                                           IOException or
                                           InvalidOperationException)
        {
            DiagnosticLog.Warning(
                "article.stylesheets_discovery_failed",
                new
                {
                    pageHost = pageUri.Host,
                    exceptionType = exception.GetType().FullName,
                    exception.Message
                });
            return [];
        }
    }

    public void Dispose() => _httpClient.Dispose();
}
