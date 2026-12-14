using System.Globalization;
using FluxReader.Core.Services;
using FluxReader.Data;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace FluxReader.Services;

public sealed class NotificationService : IDisposable
{
    private const int MaximumArticleDescriptionLength = 256;
    private readonly Lock _showSync = new();
    private AppNotificationManager? _manager;
    private bool _registered;

    public event EventHandler<NotificationInvokedEventArgs>? Activated;

    public bool IsAvailable => _registered;

    public void Register()
    {
        AppNotificationManager? manager = null;

        try
        {
            if (!AppNotificationManager.IsSupported())
            {
                return;
            }

            manager = AppNotificationManager.Default;
            manager.NotificationInvoked += OnNotificationInvoked;
            manager.Register();
            _manager = manager;
            _registered = true;
        }
        catch (Exception exception)
        {
            if (manager is not null)
            {
                try
                {
                    manager.NotificationInvoked -= OnNotificationInvoked;
                }
                catch
                {
                    // Notification cleanup must not prevent the app from starting.
                }
            }

            _manager = null;
            _registered = false;
            DiagnosticLog.Error("notifications.register_failed", exception);
        }
    }

    public void ShowNewArticles(
        IReadOnlyList<InsertedArticle> articles,
        string? feedIconUrl,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(articles);

        var manager = _manager;
        if (!_registered || manager is null || articles.Count == 0)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var feedIconUri = TryCreateIconUri(feedIconUrl);

        lock (_showSync)
        {
            manager = _manager;
            if (!_registered || manager is null)
            {
                return;
            }

            foreach (var article in articles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var articleIconUri = TryCreateIconUri(article.Article.AuthorAvatarUri?.AbsoluteUri) ?? feedIconUri;
                var description = ArticleContentParser.CreatePreviewText(
                    article.Article.Summary,
                    article.Article.Content,
                    MaximumArticleDescriptionLength);
                ShowNewArticle(
                    manager,
                    article.Id,
                    article.Article.Title,
                    description,
                    articleIconUri);
            }
        }
    }

    private static void ShowNewArticle(
        AppNotificationManager manager,
        long articleId,
        string articleTitle,
        string articleDescription,
        Uri? iconUri)
    {
        try
        {
            var builder = new AppNotificationBuilder()
                .AddArgument("action", "open")
                .AddArgument("articleId", articleId.ToString(CultureInfo.InvariantCulture))
                .AddText(articleTitle)
                .AddText(articleDescription);
            if (iconUri is not null)
            {
                builder.SetAppLogoOverride(iconUri);
            }

            var notification = builder.BuildNotification();
            notification.Expiration = DateTimeOffset.Now.AddHours(8);
            manager.Show(notification);
        }
        catch (Exception exception)
        {
            DiagnosticLog.Error("notifications.show_failed", exception, new { articleId });
        }
    }

    public void Dispose()
    {
        var manager = _manager;
        if (!_registered || manager is null)
        {
            return;
        }

        try
        {
            manager.NotificationInvoked -= OnNotificationInvoked;
            manager.Unregister();
        }
        catch (Exception exception)
        {
            DiagnosticLog.Error("notifications.unregister_failed", exception);
        }
        finally
        {
            _manager = null;
            _registered = false;
        }
    }

    private void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        var articleId = args.Arguments.TryGetValue("articleId", out var articleIdValue) &&
                        long.TryParse(
                            articleIdValue,
                            NumberStyles.None,
                            CultureInfo.InvariantCulture,
                            out var parsedArticleId) &&
                        parsedArticleId > 0
            ? parsedArticleId
            : (long?)null;
        Activated?.Invoke(this, new NotificationInvokedEventArgs(articleId));
    }

    private static Uri? TryCreateIconUri(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.IsFile &&
        File.Exists(uri.LocalPath) &&
        Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() is ".png" or ".jpg" or ".svg"
            ? uri
            : null;
}

public sealed class NotificationInvokedEventArgs(long? articleId) : EventArgs
{
    public long? ArticleId { get; } = articleId;
}
