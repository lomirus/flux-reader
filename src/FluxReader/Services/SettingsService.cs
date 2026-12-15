using System.Text.Json;
using FluxReader.Core.Services;
using FluxReader.Models;

namespace FluxReader.Services;

public sealed class SettingsService
{
    public const double DefaultFeedPaneWidth = 248;
    public const double DefaultArticleListPaneWidth = 420;
    public const int DefaultRefreshIntervalMinutes = 15;
    public const int DefaultRefreshConcurrencyLimit = 8;
    public const int DefaultRequestTimeoutSeconds = 30;

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _path;
    private readonly SemaphoreSlim _saveGate = new(1, 1);

    public SettingsService(string path)
    {
        _path = path;
    }

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (!File.Exists(_path))
            {
                return new AppSettings();
            }

            await using var stream = File.OpenRead(_path);
            var settings = await JsonSerializer.DeserializeAsync<AppSettings>(stream, SerializerOptions, cancellationToken)
                           ?? new AppSettings();
            return settings.Normalize();
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return new AppSettings();
        }
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        await _saveGate.WaitAsync(cancellationToken);
        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await using var stream = new FileStream(_path, FileMode.Create, FileAccess.Write, FileShare.None);
            await JsonSerializer.SerializeAsync(stream, settings, SerializerOptions, cancellationToken);
        }
        finally
        {
            _saveGate.Release();
        }
    }
}

public sealed record AppSettings(
    AppTheme Theme = AppTheme.System,
    double FeedPaneWidth = SettingsService.DefaultFeedPaneWidth,
    double ArticleListPaneWidth = SettingsService.DefaultArticleListPaneWidth,
    AppLanguage? Language = null,
    int RefreshIntervalMinutes = SettingsService.DefaultRefreshIntervalMinutes,
    int RefreshConcurrencyLimit = SettingsService.DefaultRefreshConcurrencyLimit,
    int RequestTimeoutSeconds = SettingsService.DefaultRequestTimeoutSeconds,
    bool LoadExternalArticleStylesheets = false,
    ProxyMode ProxyMode = ProxyMode.System,
    string CustomProxyAddress = "",
    bool ShowUnreadOnly = false,
    bool MarkArticlesReadWhenOpeningAllInBrowser = false)
{
    public AppSettings Normalize()
    {
        var theme = Enum.IsDefined(Theme) ? Theme : AppTheme.System;
        var feedPaneWidth = double.IsFinite(FeedPaneWidth) && FeedPaneWidth > 0
            ? FeedPaneWidth
            : SettingsService.DefaultFeedPaneWidth;
        var articleListPaneWidth = double.IsFinite(ArticleListPaneWidth) && ArticleListPaneWidth > 0
            ? ArticleListPaneWidth
            : SettingsService.DefaultArticleListPaneWidth;
        AppLanguage? language = Language is { } savedLanguage && Enum.IsDefined(savedLanguage)
            ? savedLanguage
            : null;
        var refreshIntervalMinutes = RefreshIntervalMinutes > 0
            ? RefreshIntervalMinutes
            : SettingsService.DefaultRefreshIntervalMinutes;
        var refreshConcurrencyLimit = RefreshConcurrencyLimit >= 0
            ? RefreshConcurrencyLimit
            : SettingsService.DefaultRefreshConcurrencyLimit;
        var requestTimeoutSeconds = RequestTimeoutSeconds is >= 0 and <= RequestTimeoutHandler.MaximumTimeoutSeconds
            ? RequestTimeoutSeconds
            : SettingsService.DefaultRequestTimeoutSeconds;
        var proxyMode = Enum.IsDefined(ProxyMode) ? ProxyMode : ProxyMode.System;
        var customProxyAddress = ConfigurableWebProxy.TryNormalizeAddress(
            CustomProxyAddress,
            out var normalizedProxyAddress)
                ? normalizedProxyAddress
                : string.Empty;
        if (proxyMode == ProxyMode.Custom && string.IsNullOrEmpty(customProxyAddress))
        {
            proxyMode = ProxyMode.System;
        }

        return this with
        {
            Theme = theme,
            FeedPaneWidth = feedPaneWidth,
            ArticleListPaneWidth = articleListPaneWidth,
            Language = language,
            RefreshIntervalMinutes = refreshIntervalMinutes,
            RefreshConcurrencyLimit = refreshConcurrencyLimit,
            RequestTimeoutSeconds = requestTimeoutSeconds,
            ProxyMode = proxyMode,
            CustomProxyAddress = customProxyAddress
        };
    }
}
