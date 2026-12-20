using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FluxReader.Core.Models;
using FluxReader.Core.Services;
using FluxReader.Data;
using FluxReader.Models;
using FluxReader.Services;
using Windows.System;

namespace FluxReader.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private const int MaximumAutoCatchUpPasses = 4;
    private readonly LocalizationService _localization;
    private readonly NotificationService _notifications;
    private readonly RssRefreshService _refreshService;
    private readonly RssRepository _repository;
    private readonly Dictionary<long, string> _feedRefreshErrors = [];
    private readonly Dictionary<long, long> _feedRefreshVersions = [];
    private readonly Dictionary<long, int> _catchUpContinuationPasses = [];
    private readonly HashSet<long> _queuedCatchUpFeedIds = [];
    private readonly HashSet<long> _selectedFeedIds = [];
    private readonly DeferredRefreshCoordinator _refreshCoordinator = new();
    private readonly List<DeferredRefreshBatch> _pendingRefreshBatches = [];
    private readonly SemaphoreSlim _pendingApplyLock = new(1, 1);
    private Task? _catchUpContinuationTask;
    private long _articleLoadVersion;
    private long _navigationSelectionVersion;
    private long _nextFeedRefreshVersion;
    private bool _isApplyingPendingUpdates;
    private bool _applyPendingWhenNotBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ArticleListTitle))]
    public partial Feed? SelectedFeed { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ArticleListTitle))]
    public partial FeedGroup? SelectedGroup { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ArticleListGlyph))]
    public partial FeedNavigationItem? SelectedNavigationItem { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedArticleNavigationItem))]
    public partial Article? SelectedArticle { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ArticleListTitle))]
    [NotifyPropertyChangedFor(nameof(IsUnreadFilterEnabled))]
    public partial ArticleFilter CurrentFilter { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string ArticleCountText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ArticleSearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int UnreadTotal { get; set; }

    public MainViewModel(
        RssRepository repository,
        RssRefreshService refreshService,
        NotificationService notifications,
        LocalizationService localization)
    {
        _repository = repository;
        _refreshService = refreshService;
        _notifications = notifications;
        _localization = localization;
        ApplyLocalization();
    }

    public event EventHandler<StatusNotificationRequestedEventArgs>? StatusNotificationRequested;

    public ObservableCollection<Feed> Feeds { get; } = [];

    public ObservableCollection<FeedGroup> FeedGroups { get; } = [];

    public ObservableCollection<FeedNavigationItem> FeedNavigationRows { get; } = [];

    public ObservableCollection<Article> Articles { get; } = [];

    public IReadOnlySet<long> SelectedFeedIds => _selectedFeedIds;

    public int SelectedFeedCount => _selectedFeedIds.Count;

    public bool IsAllArticlesSelected => _selectedFeedIds.Count == 0 && SelectedGroup is null;

    public int RefreshConcurrencyLimit { get; set; } = SettingsService.DefaultRefreshConcurrencyLimit;

    public DateTimeOffset? LastRefreshedAt => Feeds
        .Select(feed => feed.LastRefreshedAt)
        .OrderByDescending(value => value)
        .FirstOrDefault();

    public bool IsUnreadFilterEnabled => CurrentFilter == ArticleFilter.Unread;

    public bool IsRefreshIconSpinning => _refreshCoordinator.IsRefreshIconSpinning(IsBusy);

    public bool HasPendingRefreshUpdates => _refreshCoordinator.HasPendingUpdate;

    public bool ShouldShowPendingRefreshBadge => _refreshCoordinator.ShouldShowPendingBadge(IsBusy);

    public bool IsDeferredRefreshFetching => _refreshCoordinator.IsDeferredFetching;

    public bool IsDeferredRefreshPromoted => _refreshCoordinator.IsActiveFetchPromoted;

    partial void OnIsBusyChanged(bool value)
    {
        NotifyRefreshStateChanged();
        if (value || _pendingRefreshBatches.Count == 0)
        {
            return;
        }

        if (_applyPendingWhenNotBusy)
        {
            _applyPendingWhenNotBusy = false;
            _ = ApplyPendingRefreshBatchesAsync(
                reloadArticles: true,
                showStatusNotification: true,
                deferIfUserOperating: false);
            return;
        }

        if ((!_refreshCoordinator.IsUserOperating || Articles.Count == 0) &&
            _refreshCoordinator.ConsumePendingUpdate())
        {
            NotifyRefreshStateChanged();
            _ = ApplyPendingRefreshBatchesAsync(
                reloadArticles: true,
                showStatusNotification: true,
                deferIfUserOperating: true);
        }
    }

    public void SetUserOperatingInitial(bool isUserOperating)
    {
        _refreshCoordinator.SetUserOperating(isUserOperating);
        NotifyRefreshStateChanged();
    }

    public async Task SetUserOperatingAsync(
        bool isUserOperating,
        CancellationToken cancellationToken = default)
    {
        var shouldApplyPending = _refreshCoordinator.SetUserOperating(isUserOperating, IsBusy);
        NotifyRefreshStateChanged();
        if (shouldApplyPending)
        {
            await ApplyPendingRefreshBatchesAsync(
                reloadArticles: true,
                showStatusNotification: true,
                deferIfUserOperating: true,
                cancellationToken: cancellationToken);
        }
    }

    public string ArticleListTitle => SelectedFeedCount > 1
        ? _localization.Format("SelectedFeeds", SelectedFeedCount)
        : SelectedFeed?.Title ??
          SelectedGroup?.Name ??
          (CurrentFilter switch
          {
              ArticleFilter.Unread => _localization.GetString("UnreadArticles"),
              _ => _localization.GetString("AllArticles")
          });

    public string ArticleListGlyph => SelectedFeedCount > 1
        ? "\uE762"
        : SelectedNavigationItem?.Glyph ?? "\uE8F1";

    public FeedNavigationItem? SelectedArticleNavigationItem => SelectedArticle is null
        ? null
        : FindFeedNavigationItem(SelectedArticle.FeedId);

    public void ApplyLocalization()
    {
        OnPropertyChanged(nameof(ArticleListTitle));
        UpdateArticleCount();
        foreach (var article in Articles)
        {
            article.RefreshLocalization();
        }

        RebuildFeedNavigation(_selectedFeedIds.ToArray(), SelectedGroup?.Id);
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        var startedAt = Stopwatch.GetTimestamp();
        DiagnosticLog.Information("view_model.initialize_started");
        try
        {
            await _repository.InitializeAsync(cancellationToken);
            await ReloadFeedsAsync([], null, cancellationToken);
            await ReloadArticlesAsync(cancellationToken);
            if (!_notifications.IsAvailable)
            {
                ShowStatus(
                    _localization.GetString("NotificationUnavailable"),
                    StatusNotificationSeverity.Warning);
            }

            DiagnosticLog.MemorySnapshot(
                "view_model.initialize_completed",
                new
                {
                    feedCount = Feeds.Count,
                    articleCount = Articles.Count,
                    elapsedMilliseconds = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds
                });
        }
        catch (Exception exception)
        {
            DiagnosticLog.Error("view_model.initialize_failed", exception);
            ShowStatus(
                _localization.Format("InitializationFailed", exception.Message),
                StatusNotificationSeverity.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task AddFeedAsync(
        string input,
        long? groupId,
        CancellationToken cancellationToken = default)
    {
        if (IsBusy)
        {
            return;
        }

        if (!HttpUri.TryCreate(input, out var uri))
        {
            ShowStatus(
                _localization.GetString("InvalidFeedAddress"),
                StatusNotificationSeverity.Warning);
            return;
        }

        IsBusy = true;
        try
        {
            var feed = await _refreshService.AddFeedAsync(uri, groupId, cancellationToken);
            var refreshError = feed.LastRefreshError;
            if (refreshError is not null)
            {
                _feedRefreshErrors[feed.Id] = refreshError;
            }
            else
            {
                _feedRefreshErrors.Remove(feed.Id);
            }

            await ReloadFeedsAsync([feed.Id], null, cancellationToken);
            await ReloadArticlesAsync(cancellationToken);
            if (refreshError is null && feed.SyncState is { CatchUpPending: true })
            {
                ScheduleCatchUpContinuation([feed.Id]);
            }

            var status = _localization.Format("SubscribedToFeed", feed.Title);
            if (refreshError is not null)
            {
                ShowStatus(refreshError, StatusNotificationSeverity.Warning, status);
            }
            else
            {
                ShowStatus(status, StatusNotificationSeverity.Success);
            }
        }
        catch (Exception exception)
        {
            ShowStatus(
                _localization.Format("AddFeedFailed", exception.Message),
                StatusNotificationSeverity.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public IReadOnlyList<SubscriptionOutline> GetSubscriptionsForExport()
    {
        var groupNames = FeedGroups.ToDictionary(group => group.Id, group => group.Name);
        return Feeds
            .Select(feed => new SubscriptionOutline(
                feed.Title,
                new Uri(feed.Url),
                HttpUri.TryCreate(feed.SiteUrl),
                feed.GroupId is { } groupId && groupNames.TryGetValue(groupId, out var groupName)
                    ? groupName
                    : null))
            .ToArray();
    }

    public async Task<SubscriptionImportResult> ImportSubscriptionsAsync(
        SubscriptionDocument document,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (IsBusy)
        {
            throw new InvalidOperationException(_localization.GetString("SubscriptionOperationBusy"));
        }

        IsBusy = true;
        var startedAt = Stopwatch.GetTimestamp();
        var importedCount = 0;
        var skippedCount = document.SkippedOutlineCount;
        var failedCount = 0;
        var importedFeedIds = new List<long>();
        DiagnosticLog.Information(
            "opml.import_started",
            new
            {
                subscriptionCount = document.Subscriptions.Count,
                document.SkippedOutlineCount,
                existingFeedCount = Feeds.Count
            });
        try
        {
            var existingFeedUris = new HashSet<string>(
                Feeds.Select(feed => feed.Url),
                StringComparer.OrdinalIgnoreCase);
            var groupIds = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var group in FeedGroups)
            {
                groupIds.TryAdd(group.Name, group.Id);
            }

            foreach (var subscription in document.Subscriptions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (existingFeedUris.Contains(subscription.FeedUri.AbsoluteUri))
                {
                    skippedCount++;
                    continue;
                }

                try
                {
                    var groupId = await GetOrCreateImportedGroupIdAsync(
                        subscription.Group,
                        groupIds,
                        cancellationToken);
                    var importedFeedId = await _repository.AddImportedFeedAsync(
                        subscription,
                        groupId,
                        cancellationToken);
                    if (importedFeedId is null)
                    {
                        skippedCount++;
                        continue;
                    }

                    existingFeedUris.Add(subscription.FeedUri.AbsoluteUri);
                    importedFeedIds.Add(importedFeedId.Value);
                    importedCount++;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    failedCount++;
                    DiagnosticLog.Error(
                        "opml.subscription_import_failed",
                        exception,
                        new
                        {
                            feedHost = subscription.FeedUri.Host,
                            subscription.Group
                        });
                }
            }

            var selectedFeedIds = _selectedFeedIds.ToArray();
            var selectedGroupId = SelectedGroup?.Id;
            await ReloadFeedsAsync(selectedFeedIds, selectedGroupId, cancellationToken);
            await ReloadArticlesAsync(cancellationToken);
            DiagnosticLog.MemorySnapshot(
                "opml.import_completed",
                new
                {
                    importedCount,
                    skippedCount,
                    failedCount,
                    feedCount = Feeds.Count,
                    elapsedMilliseconds = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds
                });
            return new SubscriptionImportResult(
                importedCount,
                skippedCount,
                failedCount,
                importedFeedIds);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            DiagnosticLog.Information(
                "opml.import_cancelled",
                new { elapsedMilliseconds = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds });
            throw;
        }
        catch (Exception exception)
        {
            DiagnosticLog.Error(
                "opml.import_failed",
                exception,
                new { elapsedMilliseconds = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds });
            throw;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task SelectFeedsAsync(
        IReadOnlyCollection<long> feedIds,
        CancellationToken cancellationToken = default)
    {
        ApplyNavigationSelection(feedIds, selectedGroupId: null);
        await FlushPendingRefreshForViewChangeAsync(cancellationToken);
        await ReloadArticlesAsync(cancellationToken);
    }

    public async Task SelectGroupAsync(FeedGroup group, CancellationToken cancellationToken = default)
    {
        ApplyNavigationSelection([], group.Id);
        await FlushPendingRefreshForViewChangeAsync(cancellationToken);
        await ReloadArticlesAsync(cancellationToken);
    }

    public void ToggleFeedNavigationGroup(FeedNavigationItem item)
    {
        if (!item.IsGroup)
        {
            return;
        }

        var groupIndex = FeedNavigationRows.IndexOf(item);
        if (groupIndex < 0)
        {
            return;
        }

        if (item.IsExpanded)
        {
            foreach (var child in item.Children)
            {
                FeedNavigationRows.Remove(child);
            }
        }
        else
        {
            for (var index = 0; index < item.Children.Count; index++)
            {
                FeedNavigationRows.Insert(groupIndex + index + 1, item.Children[index]);
            }
        }

        item.IsExpanded = !item.IsExpanded;
    }

    public async Task SelectAllArticlesAsync(CancellationToken cancellationToken = default)
    {
        ApplyNavigationSelection([], selectedGroupId: null);
        await FlushPendingRefreshForViewChangeAsync(cancellationToken);
        await ReloadArticlesAsync(cancellationToken);
    }

    public async Task SetArticleFilterAsync(ArticleFilter filter, CancellationToken cancellationToken = default)
    {
        CurrentFilter = filter;
        await FlushPendingRefreshForViewChangeAsync(cancellationToken);
        await ReloadArticlesAsync(cancellationToken, preserveSelectedArticle: true);
    }

    public async Task SetArticleSearchQueryAsync(
        string? searchQuery,
        CancellationToken cancellationToken = default)
    {
        var normalizedSearchQuery = searchQuery?.Trim() ?? string.Empty;
        if (string.Equals(ArticleSearchQuery, normalizedSearchQuery, StringComparison.Ordinal))
        {
            return;
        }

        ArticleSearchQuery = normalizedSearchQuery;
        await FlushPendingRefreshForViewChangeAsync(cancellationToken);
        await ReloadArticlesAsync(cancellationToken);
    }

    public async Task SelectArticleAsync(Article article, CancellationToken cancellationToken = default)
    {
        SelectedArticle = article;
        if (article.IsRead)
        {
            return;
        }

        article.IsRead = true;
        await _repository.SetArticleReadAsync(article.Id, true, cancellationToken);
        var feed = Feeds.FirstOrDefault(item => item.Id == article.FeedId);
        if (feed is not null && feed.UnreadCount > 0)
        {
            feed.UnreadCount--;
            UnreadTotal = Math.Max(0, UnreadTotal - 1);
        }

        if (CurrentFilter == ArticleFilter.Unread)
        {
            UpdateArticleCount(Articles.Count(articleItem => !articleItem.IsRead));
        }
    }

    public async Task<Article?> NavigateToArticleAsync(
        long articleId,
        CancellationToken cancellationToken = default)
    {
        var targetArticle = await _repository.GetArticleAsync(articleId, cancellationToken);
        if (targetArticle is null)
        {
            return null;
        }

        ArticleSearchQuery = string.Empty;
        var selection = FeedListSelectionResolver.ResolveArticleNavigation(
            _selectedFeedIds,
            SelectedGroup?.Id,
            targetArticle.FeedId);
        ApplyNavigationSelection(selection.FeedIds, selection.GroupId);
        await FlushPendingRefreshForViewChangeAsync(cancellationToken);
        await ReloadArticlesAsync(cancellationToken);

        var article = Articles.FirstOrDefault(item => item.Id == articleId);
        if (article is null)
        {
            EnsureArticleVisible(targetArticle);
            article = Articles.FirstOrDefault(item => item.Id == articleId) ?? targetArticle;
        }

        await SelectArticleAsync(article, cancellationToken);
        return article;
    }

    private bool CanRefresh() =>
        _refreshCoordinator.CanTriggerManualRefresh(IsBusy, _isApplyingPendingUpdates);

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private async Task RefreshAsync()
    {
        var decision = _refreshCoordinator.RequestManualRefresh(IsBusy, _isApplyingPendingUpdates);
        NotifyRefreshStateChanged();
        switch (decision)
        {
            case ManualRefreshDecision.Ignore:
                return;

            case ManualRefreshDecision.StartImmediateRefresh:
                await RefreshFeedsAsync(Feeds.ToArray());
                return;

            case ManualRefreshDecision.PromoteActiveFetch:
                DiagnosticLog.Information("refresh.deferred_promoted_by_user");
                return;

            case ManualRefreshDecision.ApplyPendingNow:
                DiagnosticLog.Information("refresh.pending_applied_by_user", new { keepFetching = false });
                await ApplyPendingRefreshBatchesAsync(reloadArticles: true, showStatusNotification: true);
                return;

            case ManualRefreshDecision.ApplyPendingNowAndKeepFetching:
                DiagnosticLog.Information("refresh.pending_applied_by_user", new { keepFetching = true });
                await ApplyPendingRefreshBatchesAsync(reloadArticles: true, showStatusNotification: true);
                return;
        }
    }

    public async Task TriggerAutoRefreshAsync(CancellationToken cancellationToken = default)
    {
        if (Feeds.Count == 0)
        {
            return;
        }

        var decision = _refreshCoordinator.BeginAutoRefresh(
            IsBusy || _isApplyingPendingUpdates);
        NotifyRefreshStateChanged();
        if (decision != AutoRefreshDecision.StartDeferredFetch)
        {
            return;
        }

        await ExecuteDeferredAutoRefreshAsync(cancellationToken);
    }

    public Task RefreshFeedAsync(
        Feed feed,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(feed);
        return RefreshFeedsAsync([feed], cancellationToken);
    }

    public Task RefreshGroupAsync(
        FeedGroup group,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(group);
        return RefreshFeedsAsync(
            Feeds.Where(feed => feed.GroupId == group.Id).ToArray(),
            cancellationToken);
    }

    private async Task RefreshFeedsAsync(
        IReadOnlyCollection<Feed> feeds,
        CancellationToken cancellationToken = default)
    {
        if (IsBusy || feeds.Count == 0)
        {
            if (feeds.Count == 0)
            {
                ShowStatus(
                    _localization.GetString("AddFeedFirst"),
                    StatusNotificationSeverity.Informational);
            }

            return;
        }

        IsBusy = true;
        foreach (var feed in feeds)
        {
            AdvanceFeedRefreshVersion(feed.Id);
        }

        PrunePendingRefreshBatches(feeds.Select(feed => feed.Id).ToArray());

        var startedAt = Stopwatch.GetTimestamp();
        DiagnosticLog.Information(
            "refresh.started",
            new
            {
                feedCount = feeds.Count,
                RefreshConcurrencyLimit
            });
        try
        {
            var outcomes = await ExecuteFeedRefreshBatchAsync(feeds, notify: true, cancellationToken);
            var newArticleCount = outcomes
                .Where(outcome => outcome.Result is not null)
                .Sum(outcome => outcome.Result!.NewArticles.Count);
            var failures = outcomes
                .Where(outcome => outcome.Error is not null)
                .Select(outcome => new StatusNotificationDetail(
                    outcome.Feed.Title,
                    GetRefreshErrorMessage(outcome.Error!)))
                .OrderBy(failure => failure.Title, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();

            ShowRefreshCompletionStatus(feeds.Count, newArticleCount, failures);

            DiagnosticLog.MemorySnapshot(
                "refresh.completed",
                new
                {
                    feedCount = feeds.Count,
                    newArticleCount,
                    failureCount = failures.Length,
                    elapsedMilliseconds = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds
                });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            DiagnosticLog.Information(
                "refresh.cancelled",
                new
                {
                    feedCount = feeds.Count,
                    elapsedMilliseconds = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds
                });
            throw;
        }
        catch (Exception exception)
        {
            DiagnosticLog.Error(
                "refresh.failed",
                exception,
                new
                {
                    feedCount = feeds.Count,
                    elapsedMilliseconds = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds
                });
            throw;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task MarkCurrentListReadAsync()
    {
        if (IsBusy)
        {
            return;
        }

        var unreadArticles = Articles.Where(article => !article.IsRead).ToArray();
        await _repository.MarkArticlesReadAsync(unreadArticles.Select(article => article.Id).ToArray());
        foreach (var article in unreadArticles)
        {
            article.IsRead = true;
        }

        foreach (var unreadGroup in unreadArticles.GroupBy(article => article.FeedId))
        {
            var feed = Feeds.FirstOrDefault(item => item.Id == unreadGroup.Key);
            if (feed is not null)
            {
                feed.UnreadCount = Math.Max(0, feed.UnreadCount - unreadGroup.Count());
            }
        }

        UnreadTotal = Feeds.Sum(feed => feed.UnreadCount);
        if (CurrentFilter == ArticleFilter.Unread)
        {
            Articles.Clear();
            UpdateArticleCount();
            SelectedArticle = null;
        }

        ShowStatus(
            _localization.GetString("MarkedAllRead"),
            StatusNotificationSeverity.Success);

        if (Articles.Count == 0 && _refreshCoordinator.ConsumePendingUpdate())
        {
            NotifyRefreshStateChanged();
            await ApplyPendingRefreshBatchesAsync(reloadArticles: true, showStatusNotification: true);
        }
    }

    [RelayCommand]
    private async Task MarkSelectedArticleUnreadAsync()
    {
        var article = SelectedArticle;
        if (article is null || !article.IsRead)
        {
            return;
        }

        await _repository.SetArticleReadAsync(article.Id, false);
        article.IsRead = false;

        var feed = Feeds.FirstOrDefault(item => item.Id == article.FeedId);
        if (feed is not null)
        {
            feed.UnreadCount++;
        }

        UnreadTotal = Feeds.Sum(item => item.UnreadCount);
        if (CurrentFilter == ArticleFilter.Unread)
        {
            UpdateArticleCount(Articles.Count(item => !item.IsRead));
        }
    }

    [RelayCommand]
    private async Task OpenArticleAsync()
    {
        if (SelectedArticle is null ||
            !ArticleLinkResolver.TryGetOpenableLink(SelectedArticle.Link, out var uri))
        {
            ShowStatus(
                _localization.GetString("ArticleLinkUnavailable"),
                StatusNotificationSeverity.Warning);
            return;
        }

        await Launcher.LaunchUriAsync(uri);
    }

    public IReadOnlyList<OpenableArticleLink<Article>> GetCurrentArticleLinkTargets() =>
        ArticleLinkResolver.GroupByOpenableLink(Articles, article => article.Link);

    public void NotifyNoCurrentArticleLinks() =>
        ShowStatus(
            _localization.GetString("NoArticleLinksAvailable"),
            StatusNotificationSeverity.Warning);

    public async Task OpenArticleLinksAsync(
        IReadOnlyList<OpenableArticleLink<Article>> targets,
        bool markOpenedAsRead = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targets);

        if (targets.Count == 0)
        {
            NotifyNoCurrentArticleLinks();
            return;
        }

        var openedCount = 0;
        var openedArticles = markOpenedAsRead ? new List<Article>() : null;
        foreach (var target in targets)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                if (await Launcher.LaunchUriAsync(target.Uri))
                {
                    openedCount++;
                    openedArticles?.AddRange(target.Items);
                }
            }
            catch (Exception exception)
            {
                DiagnosticLog.Warning(
                    "articles.open_in_browser_failed",
                    new
                    {
                        host = target.Uri.Host,
                        error = exception.Message
                    });
            }
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        var markedRead = false;
        if (openedArticles is { Count: > 0 })
        {
            markedRead = await MarkOpenedArticlesReadAsync(openedArticles, cancellationToken);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        if (openedCount == 0)
        {
            ShowStatus(
                _localization.GetString("OpenArticleLinksFailed"),
                StatusNotificationSeverity.Warning);
        }
        else if (openedCount < targets.Count)
        {
            ShowStatus(
                _localization.Format("OpenedArticleLinksPartial", openedCount, targets.Count),
                StatusNotificationSeverity.Warning);
        }
        else
        {
            ShowStatus(
                _localization.FormatOpenedArticleLinks(openedCount),
                StatusNotificationSeverity.Success);
        }

        if (markedRead && Articles.Count == 0 && _refreshCoordinator.ConsumePendingUpdate())
        {
            NotifyRefreshStateChanged();
            await ApplyPendingRefreshBatchesAsync(
                reloadArticles: true,
                showStatusNotification: true,
                cancellationToken: cancellationToken);
        }
    }

    private async Task<bool> MarkOpenedArticlesReadAsync(
        IReadOnlyList<Article> openedArticles,
        CancellationToken cancellationToken)
    {
        var distinctOpenedArticles = openedArticles
            .DistinctBy(article => article.Id)
            .ToArray();
        var openedArticleIds = distinctOpenedArticles
            .Select(article => article.Id)
            .ToHashSet();

        var liveArticlesById = BuildArticleLookup(Articles);
        var unreadToPersist = distinctOpenedArticles
            .Select(article => liveArticlesById.GetValueOrDefault(article.Id, article))
            .Where(article => !article.IsRead)
            .ToArray();

        if (unreadToPersist.Length > 0)
        {
            try
            {
                await _repository.MarkArticlesReadAsync(
                    unreadToPersist.Select(article => article.Id).ToArray(),
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception exception)
            {
                DiagnosticLog.Error(
                    "articles.mark_opened_read_failed",
                    exception,
                    new { articleCount = unreadToPersist.Length });
                return false;
            }

            liveArticlesById = BuildArticleLookup(Articles);
            var newlyReadArticles = new List<Article>(unreadToPersist.Length);
            foreach (var article in unreadToPersist)
            {
                var liveArticle = liveArticlesById.GetValueOrDefault(article.Id, article);
                if (!liveArticle.IsRead)
                {
                    liveArticle.IsRead = true;
                    newlyReadArticles.Add(liveArticle);
                }

                if (!ReferenceEquals(liveArticle, article))
                {
                    article.IsRead = true;
                }
            }

            foreach (var unreadGroup in newlyReadArticles.GroupBy(article => article.FeedId))
            {
                var feed = Feeds.FirstOrDefault(item => item.Id == unreadGroup.Key);
                if (feed is not null)
                {
                    feed.UnreadCount = Math.Max(0, feed.UnreadCount - unreadGroup.Count());
                }
            }

            UnreadTotal = Feeds.Sum(feed => feed.UnreadCount);
        }

        if (CurrentFilter == ArticleFilter.Unread)
        {
            var removedAny = false;
            if (Articles.Count > 0 && Articles.All(article => openedArticleIds.Contains(article.Id)))
            {
                Articles.Clear();
                removedAny = true;
            }
            else
            {
                for (var index = Articles.Count - 1; index >= 0; index--)
                {
                    if (openedArticleIds.Contains(Articles[index].Id))
                    {
                        Articles.RemoveAt(index);
                        removedAny = true;
                    }
                }
            }

            if (SelectedArticle is { } selectedArticle &&
                openedArticleIds.Contains(selectedArticle.Id))
            {
                SelectedArticle = null;
            }

            if (removedAny || unreadToPersist.Length > 0)
            {
                UpdateArticleCount(Articles.Count(article => !article.IsRead));
            }
        }

        return true;
    }

    private static Dictionary<long, Article> BuildArticleLookup(IEnumerable<Article> articles)
    {
        var lookup = new Dictionary<long, Article>();
        foreach (var article in articles)
        {
            lookup.TryAdd(article.Id, article);
        }

        return lookup;
    }

    public async Task<bool> DeleteFeedsAsync(
        IReadOnlyCollection<Feed> feeds,
        CancellationToken cancellationToken = default)
    {
        if (feeds.Count == 0)
        {
            return false;
        }

        if (IsBusy)
        {
            DiagnosticLog.Warning(
                "feed.delete_rejected",
                new { reason = "view_model_busy", feedCount = feeds.Count });
            ShowStatus(
                _localization.GetString("SubscriptionOperationBusy"),
                StatusNotificationSeverity.Warning);
            return false;
        }

        IsBusy = true;
        try
        {
            var normalizedFeeds = feeds.DistinctBy(feed => feed.Id).ToArray();
            var deletedFeedIds = normalizedFeeds.Select(feed => feed.Id).ToHashSet();
            var selectedFeedIds = _selectedFeedIds
                .Where(feedId => !deletedFeedIds.Contains(feedId))
                .ToArray();
            var selectedGroupId = SelectedGroup?.Id;
            await _repository.DeleteFeedsAsync(deletedFeedIds, cancellationToken);
            RemoveDeletedFeeds(deletedFeedIds, selectedFeedIds, selectedGroupId);
            await ReloadArticlesAsync(cancellationToken);
            ShowStatus(
                normalizedFeeds.Length == 1
                    ? _localization.Format("FeedRemoved", normalizedFeeds[0].Title)
                    : _localization.Format("FeedsRemoved", normalizedFeeds.Length),
                StatusNotificationSeverity.Success);
            return true;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void RemoveDeletedFeeds(
        IReadOnlySet<long> deletedFeedIds,
        IReadOnlyCollection<long> selectedFeedIds,
        long? selectedGroupId)
    {
        for (var index = Feeds.Count - 1; index >= 0; index--)
        {
            if (deletedFeedIds.Contains(Feeds[index].Id))
            {
                Feeds.RemoveAt(index);
            }
        }

        // Deselect deleted rows while their navigation items still exist. This lets
        // MainWindow synchronize ListView selection without treating the subsequent
        // collection removals as a new user selection.
        ApplyNavigationSelection(selectedFeedIds, selectedGroupId);

        foreach (var groupItem in FeedNavigationRows.Where(item => item.IsGroup))
        {
            groupItem.RemoveFeedChildren(deletedFeedIds);
        }

        for (var index = FeedNavigationRows.Count - 1; index >= 0; index--)
        {
            if (FeedNavigationRows[index].Feed is { } feed &&
                deletedFeedIds.Contains(feed.Id))
            {
                FeedNavigationRows[index].Detach();
                FeedNavigationRows.RemoveAt(index);
            }
        }

        foreach (var feedId in deletedFeedIds)
        {
            _feedRefreshErrors.Remove(feedId);
            _feedRefreshVersions.Remove(feedId);
        }

        PrunePendingRefreshBatches(deletedFeedIds);

        OnPropertyChanged(nameof(LastRefreshedAt));
        UnreadTotal = Feeds.Sum(feed => feed.UnreadCount);
        OnPropertyChanged(nameof(SelectedArticleNavigationItem));
    }

    public async Task AddFeedGroupAsync(string name, CancellationToken cancellationToken = default)
    {
        if (IsBusy)
        {
            return;
        }

        var normalizedName = name.Trim();
        if (normalizedName.Length == 0)
        {
            ShowStatus(
                _localization.GetString("InvalidGroupName"),
                StatusNotificationSeverity.Warning);
            return;
        }

        IsBusy = true;
        try
        {
            var group = await _repository.AddFeedGroupAsync(normalizedName, cancellationToken);
            await ReloadFeedsAsync([], group.Id, cancellationToken);
            await ReloadArticlesAsync(cancellationToken);
            ShowStatus(
                _localization.Format("GroupCreated", group.Name),
                StatusNotificationSeverity.Success);
        }
        catch (Exception exception)
        {
            ShowStatus(
                _localization.Format("GroupOperationFailed", exception.Message),
                StatusNotificationSeverity.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task UpdateFeedSubscriptionAsync(
        Feed feed,
        string name,
        string address,
        CancellationToken cancellationToken = default)
    {
        if (IsBusy)
        {
            return;
        }

        var normalizedName = name.Trim();
        if (normalizedName.Length == 0)
        {
            ShowStatus(
                _localization.GetString("InvalidFeedName"),
                StatusNotificationSeverity.Warning);
            return;
        }

        if (!HttpUri.TryCreate(address, out var uri))
        {
            ShowStatus(
                _localization.GetString("InvalidFeedAddress"),
                StatusNotificationSeverity.Warning);
            return;
        }

        IsBusy = true;
        try
        {
            var selectedFeedIds = _selectedFeedIds.ToArray();
            var selectedGroupId = SelectedGroup?.Id;
            var updated = await _repository.UpdateFeedSubscriptionAsync(
                feed.Id,
                normalizedName,
                uri.AbsoluteUri,
                cancellationToken);
            if (!updated)
            {
                ShowStatus(
                    _localization.GetString("FeedAddressAlreadySubscribed"),
                    StatusNotificationSeverity.Warning);
                return;
            }

            if (!string.Equals(feed.Url, uri.AbsoluteUri, StringComparison.Ordinal))
            {
                _feedRefreshErrors.Remove(feed.Id);
                AdvanceFeedRefreshVersion(feed.Id);
                PrunePendingRefreshBatches([feed.Id]);
            }

            await ReloadFeedsAsync(selectedFeedIds, selectedGroupId, cancellationToken);
            await ReloadArticlesAsync(cancellationToken);
            ShowStatus(
                _localization.Format("FeedUpdated", normalizedName),
                StatusNotificationSeverity.Success);
        }
        catch (Exception exception)
        {
            ShowStatus(
                _localization.Format("FeedUpdateFailed", exception.Message),
                StatusNotificationSeverity.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task RenameFeedGroupAsync(
        FeedGroup group,
        string name,
        CancellationToken cancellationToken = default)
    {
        if (IsBusy)
        {
            return;
        }

        var normalizedName = name.Trim();
        if (normalizedName.Length == 0)
        {
            ShowStatus(
                _localization.GetString("InvalidGroupName"),
                StatusNotificationSeverity.Warning);
            return;
        }

        IsBusy = true;
        try
        {
            await _repository.RenameFeedGroupAsync(group.Id, normalizedName, cancellationToken);
            await ReloadFeedsAsync([], group.Id, cancellationToken);
            await ReloadArticlesAsync(cancellationToken);
            ShowStatus(
                _localization.Format("GroupRenamed", normalizedName),
                StatusNotificationSeverity.Success);
        }
        catch (Exception exception)
        {
            ShowStatus(
                _localization.Format("GroupOperationFailed", exception.Message),
                StatusNotificationSeverity.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task<bool> DeleteFeedGroupAsync(
        FeedGroup group,
        bool deleteFeeds,
        CancellationToken cancellationToken = default)
    {
        if (IsBusy)
        {
            DiagnosticLog.Warning(
                "feed_group.delete_rejected",
                new { reason = "view_model_busy", groupId = group.Id, deleteFeeds });
            ShowStatus(
                _localization.GetString("SubscriptionOperationBusy"),
                StatusNotificationSeverity.Warning);
            return false;
        }

        IsBusy = true;
        try
        {
            var deletedFeedIds = deleteFeeds
                ? Feeds
                    .Where(feed => feed.GroupId == group.Id)
                    .Select(feed => feed.Id)
                    .ToHashSet()
                : new HashSet<long>();
            var selectedFeedIds = _selectedFeedIds
                .Where(feedId => !deletedFeedIds.Contains(feedId))
                .ToArray();
            var selectedGroupId = SelectedGroup?.Id == group.Id ? null : SelectedGroup?.Id;
            await _repository.DeleteFeedGroupAsync(group.Id, deleteFeeds, cancellationToken);
            if (deletedFeedIds.Count > 0)
            {
                foreach (var feedId in deletedFeedIds)
                {
                    _feedRefreshErrors.Remove(feedId);
                    _feedRefreshVersions.Remove(feedId);
                }

                PrunePendingRefreshBatches(deletedFeedIds);
            }

            await ReloadFeedsAsync(selectedFeedIds, selectedGroupId, cancellationToken);
            await ReloadArticlesAsync(cancellationToken);
            ShowStatus(
                _localization.Format(
                    deleteFeeds ? "GroupAndFeedsRemoved" : "GroupRemoved",
                    group.Name),
                StatusNotificationSeverity.Success);
            return true;
        }
        catch (Exception exception)
        {
            ShowStatus(
                _localization.Format("GroupOperationFailed", exception.Message),
                StatusNotificationSeverity.Error);
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task SetFeedsGroupAsync(
        IReadOnlyCollection<Feed> feeds,
        long? groupId,
        CancellationToken cancellationToken = default)
    {
        if (IsBusy || feeds.Count == 0)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var normalizedFeeds = feeds.DistinctBy(feed => feed.Id).ToArray();
            var selectedFeedIds = _selectedFeedIds.ToArray();
            var selectedGroupId = SelectedGroup?.Id;
            await _repository.SetFeedsGroupAsync(
                normalizedFeeds.Select(feed => feed.Id).ToArray(),
                groupId,
                cancellationToken);
            await ReloadFeedsAsync(selectedFeedIds, selectedGroupId, cancellationToken);
            await ReloadArticlesAsync(cancellationToken);
            ShowStatus(
                normalizedFeeds.Length == 1
                    ? _localization.Format("FeedGroupChanged", normalizedFeeds[0].Title)
                    : _localization.Format("FeedsGroupChanged", normalizedFeeds.Length),
                StatusNotificationSeverity.Success);
        }
        catch (Exception exception)
        {
            ShowStatus(
                _localization.Format("GroupOperationFailed", exception.Message),
                StatusNotificationSeverity.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ReloadFeedsAsync(
        IReadOnlyCollection<long> selectedFeedIds,
        long? selectedGroupId,
        CancellationToken cancellationToken = default,
        bool preserveNavigationItems = false)
    {
        var groups = await _repository.GetFeedGroupsAsync(cancellationToken);
        var feeds = await _repository.GetFeedsAsync(cancellationToken);
        ApplyFeedRefreshErrors(feeds);

        if (!preserveNavigationItems || !TrySynchronizeFeedsAndNavigation(groups, feeds))
        {
            FeedGroups.Clear();
            foreach (var group in groups)
            {
                FeedGroups.Add(group);
            }

            Feeds.Clear();
            foreach (var feed in feeds)
            {
                Feeds.Add(feed);
            }

            RebuildFeedNavigation(selectedFeedIds, selectedGroupId);
        }

        OnPropertyChanged(nameof(LastRefreshedAt));
        UnreadTotal = Feeds.Sum(feed => feed.UnreadCount);
        OnPropertyChanged(nameof(ArticleListTitle));
    }

    private bool TrySynchronizeFeedsAndNavigation(
        IReadOnlyList<FeedGroup> groups,
        IReadOnlyList<Feed> feeds)
    {
        if (groups.Count != FeedGroups.Count || feeds.Count != Feeds.Count)
        {
            return false;
        }

        var currentGroups = FeedGroups.ToDictionary(group => group.Id);
        var currentFeeds = Feeds.ToDictionary(feed => feed.Id);
        if (groups.Any(group =>
                !currentGroups.TryGetValue(group.Id, out var currentGroup) ||
                !string.Equals(currentGroup.Name, group.Name, StringComparison.Ordinal)) ||
            feeds.Any(feed =>
                !currentFeeds.TryGetValue(feed.Id, out var currentFeed) ||
                !string.Equals(currentFeed.Url, feed.Url, StringComparison.Ordinal) ||
                currentFeed.GroupId != feed.GroupId))
        {
            return false;
        }

        var rootItems = FeedNavigationRows
            .Where(item => !item.IsChild)
            .ToArray();
        var feedItems = rootItems
            .Where(item => item.Feed is not null)
            .ToDictionary(item => item.Feed!.Id);
        var groupItems = rootItems
            .Where(item => item.Group is not null)
            .ToDictionary(item => item.Group!.Id);
        if (feedItems.Count != feeds.Count(feed => feed.GroupId is null) ||
            groupItems.Count != groups.Count ||
            feeds.Any(feed => feed.GroupId is null && !feedItems.ContainsKey(feed.Id)) ||
            groups.Any(group => !groupItems.ContainsKey(group.Id)))
        {
            return false;
        }

        foreach (var group in groups)
        {
            var childIds = groupItems[group.Id].Children
                .Select(item => item.Feed!.Id)
                .ToHashSet();
            if (!childIds.SetEquals(feeds
                    .Where(feed => feed.GroupId == group.Id)
                    .Select(feed => feed.Id)))
            {
                return false;
            }
        }

        foreach (var feed in feeds)
        {
            UpdateFeed(currentFeeds[feed.Id], feed);
        }

        var synchronizedGroups = groups
            .Select(group => currentGroups[group.Id])
            .ToArray();
        var synchronizedFeeds = feeds
            .Select(feed => currentFeeds[feed.Id])
            .ToArray();
        SynchronizeItems(FeedGroups, synchronizedGroups);
        SynchronizeItems(Feeds, synchronizedFeeds);

        var navigationRows = new List<FeedNavigationItem>();
        foreach (var feed in synchronizedFeeds.Where(feed => feed.GroupId is null))
        {
            navigationRows.Add(feedItems[feed.Id]);
        }

        foreach (var group in synchronizedGroups)
        {
            var groupItem = groupItems[group.Id];
            var childItems = groupItem.Children.ToDictionary(item => item.Feed!.Id);
            var synchronizedChildren = synchronizedFeeds
                .Where(feed => feed.GroupId == group.Id)
                .Select(feed => childItems[feed.Id])
                .ToArray();
            SynchronizeItems(groupItem.Children, synchronizedChildren);
            navigationRows.Add(groupItem);
            if (groupItem.IsExpanded)
            {
                navigationRows.AddRange(synchronizedChildren);
            }
        }

        SynchronizeItems(FeedNavigationRows, navigationRows);
        return true;
    }

    private static void UpdateFeed(Feed target, Feed source)
    {
        target.Title = source.Title;
        target.SiteUrl = source.SiteUrl;
        target.Description = source.Description;
        target.IconUrl = source.IconUrl;
        target.LastRefreshedAt = source.LastRefreshedAt;
        target.LastRefreshError = source.LastRefreshError;
        target.UnreadCount = source.UnreadCount;
        target.ETag = source.ETag;
        target.LastModifiedAt = source.LastModifiedAt;
        target.SyncState = source.SyncState;
    }

    private async Task ReloadArticlesAsync(
        CancellationToken cancellationToken = default,
        bool preserveSelectedArticle = false)
    {
        var loadVersion = Interlocked.Increment(ref _articleLoadVersion);
        var selectionVersion = Volatile.Read(ref _navigationSelectionVersion);
        var feedIds = _selectedFeedIds.ToArray();
        var groupId = SelectedGroup?.Id;
        var filter = CurrentFilter;
        var searchQuery = ArticleSearchQuery;
        var articles = await _repository.GetArticlesAsync(
            feedIds.Length == 0 ? null : feedIds,
            groupId,
            filter,
            searchQuery,
            cancellationToken);
        if (loadVersion != Volatile.Read(ref _articleLoadVersion) ||
            selectionVersion != Volatile.Read(ref _navigationSelectionVersion))
        {
            return;
        }

        var showFeedTitle = SelectedFeedCount != 1;
        foreach (var article in articles)
        {
            article.ShowFeedTitle = showFeedTitle;
            article.FeedNavigationItem = FindFeedNavigationItem(article.FeedId);
        }

        if (preserveSelectedArticle)
        {
            SynchronizeArticles(articles, SelectedArticle);
        }
        else
        {
            Articles.Clear();
            foreach (var article in articles)
            {
                Articles.Add(article);
            }

            SelectedArticle = null;
        }

        UpdateArticleCount(articles.Count);
        OnPropertyChanged(nameof(ArticleListTitle));
    }

    private void EnsureArticleVisible(Article article)
    {
        if (Articles.Any(item => item.Id == article.Id))
        {
            return;
        }

        article.ShowFeedTitle = SelectedFeedCount != 1;
        article.FeedNavigationItem = FindFeedNavigationItem(article.FeedId);
        Articles.Insert(FindArticleInsertIndex(article), article);
        UpdateArticleCount();
    }

    private void ApplyCompletedFeedToUi(FeedRefreshOutcome outcome)
    {
        var feed = Feeds.FirstOrDefault(item => item.Id == outcome.Feed.Id);
        if (feed is not null)
        {
            if (outcome.Result is { } result)
            {
                if (!string.IsNullOrEmpty(result.FeedIconUrl))
                {
                    feed.IconUrl = result.FeedIconUrl;
                }

                feed.LastRefreshedAt = DateTimeOffset.UtcNow;
                if (result.NewArticles.Count > 0)
                {
                    feed.UnreadCount += result.NewArticles.Count;
                }
            }

            feed.LastRefreshError = outcome.Error is { } error ? GetRefreshErrorMessage(error) : null;
        }

        UnreadTotal = Feeds.Sum(item => item.UnreadCount);
        OnPropertyChanged(nameof(LastRefreshedAt));

        if (outcome.Result is { NewArticles.Count: > 0 } refreshResult)
        {
            InsertNewArticles(outcome.Feed, refreshResult.NewArticles);
        }
    }

    private void InsertNewArticles(Feed refreshedFeed, IReadOnlyList<InsertedArticle> insertedArticles)
    {
        var feed = Feeds.FirstOrDefault(item => item.Id == refreshedFeed.Id) ?? refreshedFeed;
        if (!IsFeedVisibleInCurrentArticleList(feed.Id, feed.GroupId))
        {
            return;
        }

        var searchQuery = ArticleSearchQuery;
        var showFeedTitle = SelectedFeedCount != 1;
        var navigationItem = FindFeedNavigationItem(feed.Id);
        var insertedCount = 0;
        foreach (var inserted in insertedArticles
                     .OrderByDescending(item => item.Article.PublishedAt)
                     .ThenByDescending(item => item.Id))
        {
            if (Articles.Any(item => item.Id == inserted.Id) ||
                ArticleSearchMatcher.GetMatchRank(
                    inserted.Article.Title,
                    inserted.Article.Summary,
                    inserted.Article.Content,
                    searchQuery) == ArticleSearchMatcher.NoMatchRank)
            {
                continue;
            }

            var article = new Article
            {
                Id = inserted.Id,
                FeedId = feed.Id,
                ExternalId = inserted.Article.ExternalId,
                FeedTitle = feed.Title,
                Title = inserted.Article.Title,
                Link = inserted.Article.Link?.AbsoluteUri ?? string.Empty,
                Author = inserted.Article.Author,
                AuthorAvatarUrl = inserted.Article.AuthorAvatarUri?.AbsoluteUri ?? string.Empty,
                PublishedAt = inserted.Article.PublishedAt,
                Summary = inserted.Article.Summary,
                Content = inserted.Article.Content,
                IsRead = false,
                ShowFeedTitle = showFeedTitle,
                FeedNavigationItem = navigationItem
            };
            Articles.Insert(FindArticleInsertIndex(article), article);
            insertedCount++;
        }

        if (insertedCount > 0)
        {
            UpdateArticleCount();
        }
    }

    private bool IsFeedVisibleInCurrentArticleList(long feedId, long? feedGroupId) =>
        _selectedFeedIds.Count > 0
            ? _selectedFeedIds.Contains(feedId)
            : SelectedGroup is null || SelectedGroup.Id == feedGroupId;

    private int FindArticleInsertIndex(Article article)
    {
        var articleTime = article.PublishedAt ?? DateTimeOffset.MinValue;
        for (var index = 0; index < Articles.Count; index++)
        {
            var current = Articles[index];
            var currentTime = current.PublishedAt ?? DateTimeOffset.MinValue;
            var timeCompare = articleTime.CompareTo(currentTime);
            if (timeCompare > 0 || (timeCompare == 0 && article.Id > current.Id))
            {
                return index;
            }
        }

        return Articles.Count;
    }

    private void SynchronizeArticles(IReadOnlyList<Article> articles, Article? selectedArticle)
    {
        var currentArticles = Articles.ToDictionary(article => article.Id);
        if (selectedArticle is not null)
        {
            currentArticles[selectedArticle.Id] = selectedArticle;
        }

        IReadOnlyList<Article> synchronizedArticles = articles
            .Select(article =>
            {
                if (!currentArticles.TryGetValue(article.Id, out var existing))
                {
                    return article;
                }

                existing.ShowFeedTitle = article.ShowFeedTitle;
                existing.FeedNavigationItem = article.FeedNavigationItem;
                if (!string.IsNullOrEmpty(article.AuthorAvatarUrl))
                {
                    existing.AuthorAvatarUrl = article.AuthorAvatarUrl;
                }

                return existing;
            })
            .ToArray();
        if (selectedArticle is not null)
        {
            synchronizedArticles = SelectedItemPreserver.Preserve(
                synchronizedArticles,
                selectedArticle,
                Articles.IndexOf(selectedArticle),
                article => article.Id);
        }

        SynchronizeItems(Articles, synchronizedArticles);
    }

    private static void SynchronizeItems<T>(
        ObservableCollection<T> collection,
        IReadOnlyList<T> items)
        where T : class
    {
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            if (index < collection.Count && ReferenceEquals(collection[index], item))
            {
                continue;
            }

            var currentIndex = collection.IndexOf(item);
            if (currentIndex >= 0)
            {
                collection.Move(currentIndex, index);
            }
            else
            {
                collection.Insert(index, item);
            }
        }

        while (collection.Count > items.Count)
        {
            collection.RemoveAt(collection.Count - 1);
        }
    }

    private void UpdateArticleCount(int? count = null) =>
        ArticleCountText = _localization.FormatArticleCount(count ?? Articles.Count);

    private void RebuildFeedNavigation(
        IReadOnlyCollection<long> selectedFeedIds,
        long? selectedGroupId)
    {
        var expansionStates = FeedNavigationRows
            .Where(item => item.Group is not null)
            .ToDictionary(item => item.Group!.Id, item => item.IsExpanded);
        var actionLabels = new FeedNavigationItem.ActionLabels(
            _localization.GetString("RefreshFeed"),
            _localization.GetString("RefreshGroup"),
            _localization.GetString("EditFeed"),
            _localization.GetString("ChangeGroup"),
            _localization.GetString("Remove"),
            _localization.GetString("RenameGroup"),
            _localization.GetString("RemoveGroup"),
            _localization.GetString("FeedRefreshFailed"));
        foreach (var row in FeedNavigationRows)
        {
            if (!row.IsChild)
            {
                row.Detach();
            }
        }

        FeedNavigationRows.Clear();

        var ungroupedItems = Feeds
            .Where(feed => feed.GroupId is null)
            .Select(feed => FeedNavigationItem.ForFeed(feed, actionLabels))
            .ToArray();
        foreach (var item in ungroupedItems)
        {
            FeedNavigationRows.Add(item);
        }

        foreach (var group in FeedGroups)
        {
            var item = FeedNavigationItem.ForGroup(
                group,
                Feeds.Where(feed => feed.GroupId == group.Id),
                actionLabels);
            item.IsExpanded = !expansionStates.TryGetValue(group.Id, out var isExpanded) || isExpanded;
            FeedNavigationRows.Add(item);
            if (item.IsExpanded)
            {
                foreach (var child in item.Children)
                {
                    FeedNavigationRows.Add(child);
                }
            }
        }

        ApplyNavigationSelection(selectedFeedIds, selectedGroupId);
        OnPropertyChanged(nameof(SelectedArticleNavigationItem));
    }

    private void ApplyNavigationSelection(
        IReadOnlyCollection<long> selectedFeedIds,
        long? selectedGroupId)
    {
        var availableFeedIds = Feeds.Select(feed => feed.Id).ToHashSet();
        var normalizedFeedIds = selectedFeedIds
            .Where(availableFeedIds.Contains)
            .ToHashSet();
        var selectedGroup = normalizedFeedIds.Count == 0 && selectedGroupId is not null
            ? FeedGroups.FirstOrDefault(group => group.Id == selectedGroupId.Value)
            : null;
        var selectionChanged = !_selectedFeedIds.SetEquals(normalizedFeedIds) ||
                               SelectedGroup?.Id != selectedGroup?.Id;

        _selectedFeedIds.Clear();
        _selectedFeedIds.UnionWith(normalizedFeedIds);
        SelectedFeed = _selectedFeedIds.Count == 1
            ? Feeds.FirstOrDefault(feed => _selectedFeedIds.Contains(feed.Id))
            : null;
        SelectedGroup = selectedGroup;
        SelectedNavigationItem = SelectedFeed is not null
            ? FindFeedNavigationItem(SelectedFeed.Id)
            : SelectedGroup is not null
                ? FeedNavigationRows.FirstOrDefault(item => item.Group?.Id == SelectedGroup.Id)
                : null;

        if (selectionChanged)
        {
            Interlocked.Increment(ref _navigationSelectionVersion);
        }

        OnPropertyChanged(nameof(SelectedFeedIds));
        OnPropertyChanged(nameof(SelectedFeedCount));
        OnPropertyChanged(nameof(IsAllArticlesSelected));
        OnPropertyChanged(nameof(ArticleListTitle));
        OnPropertyChanged(nameof(ArticleListGlyph));
    }

    private FeedNavigationItem? FindFeedNavigationItem(long feedId) =>
        FeedNavigationRows
            .Where(item => !item.IsChild)
            .SelectMany(item => item.IsGroup ? item.Children : [item])
            .FirstOrDefault(item => item.Feed?.Id == feedId);

    public void RefreshImportedFeedsInBackground(
        IReadOnlyList<long> feedIds,
        CancellationToken cancellationToken = default)
    {
        if (feedIds.Count > 0)
        {
            DiagnosticLog.Information(
                "opml.background_refresh_scheduled",
                new
                {
                    importedFeedCount = feedIds.Count,
                    IsBusy
                });
            _ = RefreshImportedFeedsCoreAsync(feedIds, cancellationToken);
        }
    }

    private async Task RefreshImportedFeedsCoreAsync(
        IReadOnlyList<long> feedIds,
        CancellationToken cancellationToken)
    {
        if (IsBusy)
        {
            DiagnosticLog.Warning(
                "opml.background_refresh_rejected",
                new
                {
                    reason = "view_model_busy",
                    importedFeedCount = feedIds.Count
                });
            return;
        }

        IsBusy = true;
        var startedAt = Stopwatch.GetTimestamp();
        try
        {
            var importedFeedIds = feedIds.ToHashSet();
            var importedFeeds = Feeds
                .Where(feed => importedFeedIds.Contains(feed.Id))
                .ToArray();
            var outcomes = await ExecuteFeedRefreshBatchAsync(importedFeeds, notify: false, cancellationToken);
            DiagnosticLog.MemorySnapshot(
                "opml.background_refresh_completed",
                new
                {
                    requestedFeedCount = feedIds.Count,
                    refreshedFeedCount = importedFeeds.Length,
                    failureCount = outcomes.Count(outcome => outcome.Error is not null),
                    newArticleCount = outcomes
                        .Where(outcome => outcome.Result is not null)
                        .Sum(outcome => outcome.Result!.NewArticles.Count),
                    elapsedMilliseconds = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds
                });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            DiagnosticLog.Information(
                "opml.background_refresh_cancelled",
                new
                {
                    importedFeedCount = feedIds.Count,
                    elapsedMilliseconds = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds
                });
        }
        catch (Exception exception)
        {
            DiagnosticLog.Error(
                "opml.background_refresh_failed",
                exception,
                new
                {
                    importedFeedCount = feedIds.Count,
                    elapsedMilliseconds = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds
                });
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task<long?> GetOrCreateImportedGroupIdAsync(
        string? groupName,
        IDictionary<string, long> groupIds,
        CancellationToken cancellationToken)
    {
        var normalizedName = groupName?.Trim();
        if (string.IsNullOrEmpty(normalizedName))
        {
            return null;
        }

        if (normalizedName.Length > 100)
        {
            normalizedName = normalizedName[..100].TrimEnd();
        }

        if (groupIds.TryGetValue(normalizedName, out var existingGroupId))
        {
            return existingGroupId;
        }

        var group = await _repository.AddFeedGroupAsync(normalizedName, cancellationToken);
        groupIds.Add(group.Name, group.Id);
        return group.Id;
    }

    private async Task<FeedRefreshOutcome[]> ExecuteFeedRefreshBatchAsync(
        IReadOnlyCollection<Feed> feeds,
        bool notify,
        CancellationToken cancellationToken)
    {
        var outcomes = await TaskConcurrency.WhenAllAsync(
            feeds,
            RefreshConcurrencyLimit,
            (feed, token) => RefreshFeedCoreAndApplyAsync(feed, notify, token),
            cancellationToken);
        var selectedFeedIds = _selectedFeedIds.ToArray();
        var selectedGroupId = SelectedGroup?.Id;
        await ReloadFeedsAsync(
            selectedFeedIds,
            selectedGroupId,
            cancellationToken,
            preserveNavigationItems: true);
        await ReloadArticlesAsync(cancellationToken, preserveSelectedArticle: true);
        var pendingCatchUpFeedIds = outcomes
            .Where(outcome => outcome.Error is null && outcome.Result is { HasPendingCatchUp: true })
            .Select(outcome => outcome.Feed.Id)
            .ToArray();
        if (pendingCatchUpFeedIds.Length > 0)
        {
            ScheduleCatchUpContinuation(pendingCatchUpFeedIds);
        }

        return outcomes;
    }

    private void ScheduleCatchUpContinuation(IEnumerable<long> feedIds)
    {
        var anyQueued = false;
        foreach (var feedId in feedIds)
        {
            _catchUpContinuationPasses[feedId] = 0;
            _queuedCatchUpFeedIds.Add(feedId);
            anyQueued = true;
        }

        if (anyQueued && (_catchUpContinuationTask is null || _catchUpContinuationTask.IsCompleted))
        {
            _catchUpContinuationTask = RunCatchUpContinuationLoopAsync();
        }
    }

    private async Task RunCatchUpContinuationLoopAsync()
    {
        try
        {
            while (_queuedCatchUpFeedIds.Count > 0)
            {
                if (IsBusy || _isApplyingPendingUpdates)
                {
                    await Task.Delay(500);
                    continue;
                }

                var feedIds = _queuedCatchUpFeedIds.ToArray();
                _queuedCatchUpFeedIds.Clear();

                var pendingFeedIds = _pendingRefreshBatches
                    .SelectMany(batch => batch.Outcomes)
                    .Select(outcome => outcome.Snapshot.FeedId)
                    .ToHashSet();

                var targets = new List<DeferredRefreshTarget>();
                foreach (var feedId in feedIds)
                {
                    if (pendingFeedIds.Contains(feedId))
                    {
                        _catchUpContinuationPasses.Remove(feedId);
                        continue;
                    }

                    var feed = Feeds.FirstOrDefault(item => item.Id == feedId);
                    if (feed is null || feed.SyncState is not { CatchUpPending: true })
                    {
                        _catchUpContinuationPasses.Remove(feedId);
                        continue;
                    }

                    var pass = _catchUpContinuationPasses.GetValueOrDefault(feedId);
                    if (pass >= MaximumAutoCatchUpPasses)
                    {
                        _catchUpContinuationPasses.Remove(feedId);
                        continue;
                    }

                    _catchUpContinuationPasses[feedId] = pass + 1;
                    targets.Add(new DeferredRefreshTarget(
                        FeedRefreshSnapshot.FromFeed(feed),
                        _feedRefreshVersions.GetValueOrDefault(feedId)));
                }

                if (targets.Count == 0)
                {
                    break;
                }

                var downloadOutcomes = await TaskConcurrency.WhenAllAsync(
                    targets,
                    RefreshConcurrencyLimit,
                    DownloadFeedForCatchUpAsync,
                    CancellationToken.None);

                var validOutcomes = downloadOutcomes
                    .Where(outcome => outcome is not null)
                    .Cast<DeferredFeedDownloadOutcome>()
                    .Where(IsOutcomeStillCurrent)
                    .ToArray();
                if (validOutcomes.Length == 0)
                {
                    continue;
                }

                if (_refreshCoordinator.IsUserOperating && Articles.Count > 0)
                {
                    await HandleDeferredCatchUpOutcomesAsync(validOutcomes);
                    continue;
                }

                while (IsBusy || _isApplyingPendingUpdates)
                {
                    await Task.Delay(500);
                }

                validOutcomes = validOutcomes
                    .Where(IsOutcomeStillCurrent)
                    .ToArray();
                if (validOutcomes.Length == 0)
                {
                    continue;
                }

                if (_refreshCoordinator.IsUserOperating && Articles.Count > 0)
                {
                    await HandleDeferredCatchUpOutcomesAsync(validOutcomes);
                    continue;
                }

                await CommitAndApplyCatchUpOutcomesAsync(validOutcomes);
            }
        }
        catch (Exception exception)
        {
            DiagnosticLog.Error("refresh.catchup_continuation_loop_failed", exception);
        }
    }

    private async Task<DeferredFeedDownloadOutcome?> DownloadFeedForCatchUpAsync(
        DeferredRefreshTarget target,
        CancellationToken cancellationToken)
    {
        try
        {
            var update = await _refreshService.DownloadFeedUpdateAsync(target.Snapshot, cancellationToken);
            if (!IsOutcomeStillCurrent(target.Snapshot.FeedId, target.Snapshot.Url, target.FeedRefreshVersion))
            {
                return null;
            }

            return new DeferredFeedDownloadOutcome(
                target.Snapshot,
                target.FeedRefreshVersion,
                update,
                update.OlderPagesError);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception exception)
        {
            DiagnosticLog.Error(
                "refresh.catchup_continuation_failed",
                exception,
                new
                {
                    feedId = target.Snapshot.FeedId,
                    feedHost = HttpUri.TryCreate(target.Snapshot.Url)?.Host
                });
            if (!IsOutcomeStillCurrent(target.Snapshot.FeedId, target.Snapshot.Url, target.FeedRefreshVersion))
            {
                return null;
            }

            return new DeferredFeedDownloadOutcome(
                target.Snapshot,
                target.FeedRefreshVersion,
                Update: null,
                Error: exception);
        }
    }

    private async Task HandleDeferredCatchUpOutcomesAsync(
        IReadOnlyList<DeferredFeedDownloadOutcome> outcomes)
    {
        var batchHasChanges = await HasMeaningfulDeferredChangesAsync(outcomes, CancellationToken.None);
        var currentOutcomes = outcomes.Where(IsOutcomeStillCurrent).ToArray();
        if (currentOutcomes.Length == 0)
        {
            return;
        }

        if (!_refreshCoordinator.IsUserOperating || Articles.Count == 0)
        {
            while (IsBusy || _isApplyingPendingUpdates)
            {
                await Task.Delay(500);
            }

            currentOutcomes = currentOutcomes.Where(IsOutcomeStillCurrent).ToArray();
            if (currentOutcomes.Length == 0)
            {
                return;
            }

            if (!_refreshCoordinator.IsUserOperating || Articles.Count == 0)
            {
                await CommitAndApplyCatchUpOutcomesAsync(currentOutcomes);
                return;
            }
        }

        if (batchHasChanges)
        {
            _pendingRefreshBatches.Add(new DeferredRefreshBatch(
                currentOutcomes,
                DateTimeOffset.UtcNow,
                NotifyNewArticles: false,
                HasMeaningfulChanges: true));
            foreach (var outcome in currentOutcomes)
            {
                _catchUpContinuationPasses.Remove(outcome.Snapshot.FeedId);
            }

            _refreshCoordinator.MarkPendingUpdate();
            NotifyRefreshStateChanged();
            DiagnosticLog.Information(
                "refresh.catchup_continuation_staged",
                new
                {
                    feedCount = currentOutcomes.Length,
                    pendingBatchCount = _pendingRefreshBatches.Count
                });
            return;
        }

        await CommitMetadataOnlyDeferredOutcomesAsync(currentOutcomes, CancellationToken.None);
        foreach (var outcome in currentOutcomes)
        {
            if (outcome.Error is null &&
                outcome.Update is { OlderPagesError: null, SyncState.CatchUpPending: true })
            {
                _queuedCatchUpFeedIds.Add(outcome.Snapshot.FeedId);
            }
            else
            {
                _catchUpContinuationPasses.Remove(outcome.Snapshot.FeedId);
            }
        }

        DiagnosticLog.Information(
            "refresh.catchup_continuation_completed_no_changes",
            new
            {
                feedCount = currentOutcomes.Length,
                remainingCount = _queuedCatchUpFeedIds.Count
            });
    }

    private async Task CommitAndApplyCatchUpOutcomesAsync(
        IReadOnlyList<DeferredFeedDownloadOutcome> outcomes)
    {
        var anyCommitted = false;
        var insertedCount = 0;
        var failures = new List<StatusNotificationDetail>();

        foreach (var outcome in outcomes)
        {
            var currentFeed = Feeds.FirstOrDefault(item => item.Id == outcome.Snapshot.FeedId);
            if (currentFeed is null ||
                !string.Equals(currentFeed.Url, outcome.Snapshot.Url, StringComparison.Ordinal) ||
                _feedRefreshVersions.GetValueOrDefault(outcome.Snapshot.FeedId) > outcome.FeedRefreshVersion)
            {
                continue;
            }

            FeedRefreshOutcome appliedOutcome;
            if (outcome.Update is { } update)
            {
                try
                {
                    var result = await _refreshService.CommitDownloadedFeedUpdateAsync(
                        update,
                        verifyPreviousRefresh: true,
                        CancellationToken.None);
                    appliedOutcome = new FeedRefreshOutcome(currentFeed, result, result.OlderPagesError);
                }
                catch (Exception exception)
                {
                    DiagnosticLog.Error(
                        "refresh.catchup_continuation_failed",
                        exception,
                        new
                        {
                            feedId = outcome.Snapshot.FeedId,
                            feedHost = HttpUri.TryCreate(outcome.Snapshot.Url)?.Host
                        });
                    appliedOutcome = new FeedRefreshOutcome(currentFeed, null, exception);
                }
            }
            else
            {
                appliedOutcome = new FeedRefreshOutcome(currentFeed, null, outcome.Error);
            }

            anyCommitted = true;
            insertedCount += appliedOutcome.Result?.NewArticles.Count ?? 0;
            UpdateFeedRefreshError(appliedOutcome);
            ApplyCompletedFeedToUi(appliedOutcome);
            if (appliedOutcome.Error is not null)
            {
                _catchUpContinuationPasses.Remove(appliedOutcome.Feed.Id);
                failures.Add(new StatusNotificationDetail(
                    appliedOutcome.Feed.Title,
                    GetRefreshErrorMessage(appliedOutcome.Error)));
            }
            else if (appliedOutcome.Result is { HasPendingCatchUp: true })
            {
                _queuedCatchUpFeedIds.Add(appliedOutcome.Feed.Id);
            }
            else
            {
                _catchUpContinuationPasses.Remove(appliedOutcome.Feed.Id);
            }
        }

        if (anyCommitted)
        {
            while (IsBusy || _isApplyingPendingUpdates)
            {
                await Task.Delay(500);
            }

            var selectedFeedIds = _selectedFeedIds.ToArray();
            var selectedGroupId = SelectedGroup?.Id;
            await ReloadFeedsAsync(
                selectedFeedIds,
                selectedGroupId,
                CancellationToken.None,
                preserveNavigationItems: true);
            await ReloadArticlesAsync(CancellationToken.None, preserveSelectedArticle: true);

            DiagnosticLog.Information(
                "refresh.catchup_continuation_completed",
                new
                {
                    feedCount = outcomes.Count,
                    newArticleCount = insertedCount,
                    failureCount = failures.Count,
                    remainingCount = _queuedCatchUpFeedIds.Count
                });
        }

        if (failures.Count > 0)
        {
            ShowRefreshCompletionStatus(failures.Count, newArticleCount: insertedCount, failures);
        }
    }

    private bool IsOutcomeStillCurrent(DeferredFeedDownloadOutcome outcome) =>
        IsOutcomeStillCurrent(outcome.Snapshot.FeedId, outcome.Snapshot.Url, outcome.FeedRefreshVersion);

    private bool IsOutcomeStillCurrent(long feedId, string feedUrl, long expectedRefreshVersion)
    {
        var currentFeed = Feeds.FirstOrDefault(item => item.Id == feedId);
        return currentFeed is not null &&
               string.Equals(currentFeed.Url, feedUrl, StringComparison.Ordinal) &&
               _feedRefreshVersions.GetValueOrDefault(feedId) <= expectedRefreshVersion;
    }

    private async Task<FeedRefreshOutcome> RefreshFeedCoreAndApplyAsync(
        Feed feed,
        bool notify,
        CancellationToken cancellationToken)
    {
        var outcome = await RefreshFeedCoreAsync(feed, cancellationToken);
        try
        {
            UpdateFeedRefreshError(outcome);
            ApplyCompletedFeedToUi(outcome);
            if (notify && outcome.Result is { } result)
            {
                _notifications.ShowNewArticles(
                    result.NewArticles,
                    result.FeedIconUrl,
                    cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            DiagnosticLog.Error(
                "refresh.feed_ui_update_failed",
                exception,
                new
                {
                    feedId = feed.Id,
                    feedHost = HttpUri.TryCreate(feed.Url)?.Host
                });
        }

        return outcome;
    }

    private async Task<FeedRefreshOutcome> RefreshFeedCoreAsync(
        Feed feed,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await _refreshService.RefreshAsync(feed, cancellationToken);
            return new FeedRefreshOutcome(feed, result, result.OlderPagesError);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            DiagnosticLog.Error(
                "refresh.feed_failed",
                exception,
                new
                {
                    feedId = feed.Id,
                    feedHost = HttpUri.TryCreate(feed.Url)?.Host
                });
            return new FeedRefreshOutcome(feed, null, exception);
        }
    }

    private void UpdateFeedRefreshError(FeedRefreshOutcome outcome) =>
        UpdateFeedRefreshError(outcome.Feed.Id, outcome.Error);

    private void UpdateFeedRefreshError(long feedId, Exception? error)
    {
        if (error is null)
        {
            _feedRefreshErrors.Remove(feedId);
        }
        else
        {
            _feedRefreshErrors[feedId] = GetRefreshErrorMessage(error);
        }
    }

    private void NotifyRefreshStateChanged()
    {
        OnPropertyChanged(nameof(IsRefreshIconSpinning));
        OnPropertyChanged(nameof(HasPendingRefreshUpdates));
        OnPropertyChanged(nameof(ShouldShowPendingRefreshBadge));
        OnPropertyChanged(nameof(IsDeferredRefreshFetching));
        OnPropertyChanged(nameof(IsDeferredRefreshPromoted));
        RefreshCommand.NotifyCanExecuteChanged();
    }

    private long AdvanceFeedRefreshVersion(long feedId)
    {
        var version = ++_nextFeedRefreshVersion;
        _feedRefreshVersions[feedId] = version;
        return version;
    }

    private void PrunePendingRefreshBatches(IReadOnlyCollection<long> feedIds)
    {
        if (_pendingRefreshBatches.Count == 0 || feedIds.Count == 0)
        {
            return;
        }

        var removedIds = feedIds.ToHashSet();
        for (var index = _pendingRefreshBatches.Count - 1; index >= 0; index--)
        {
            var remaining = _pendingRefreshBatches[index].Outcomes
                .Where(outcome => !removedIds.Contains(outcome.Snapshot.FeedId))
                .ToArray();
            if (remaining.Length == 0)
            {
                _pendingRefreshBatches.RemoveAt(index);
            }
            else if (remaining.Length != _pendingRefreshBatches[index].Outcomes.Count)
            {
                _pendingRefreshBatches[index] = _pendingRefreshBatches[index] with { Outcomes = remaining };
            }
        }

        if (_pendingRefreshBatches.Count == 0)
        {
            _applyPendingWhenNotBusy = false;
            _refreshCoordinator.ClearPendingUpdate();
            NotifyRefreshStateChanged();
        }
    }

    private async Task FlushPendingRefreshForViewChangeAsync(CancellationToken cancellationToken)
    {
        if (!_refreshCoordinator.ConsumePendingUpdate())
        {
            return;
        }

        NotifyRefreshStateChanged();
        await ApplyPendingRefreshBatchesAsync(
            reloadArticles: false,
            showStatusNotification: true,
            cancellationToken: cancellationToken);
    }

    private async Task ExecuteDeferredAutoRefreshAsync(CancellationToken cancellationToken)
    {
        var startedAt = Stopwatch.GetTimestamp();
        var targets = BuildEffectiveDeferredRefreshTargets();
        if (targets.Length == 0)
        {
            _refreshCoordinator.CancelDeferredFetch();
            NotifyRefreshStateChanged();
            return;
        }

        DiagnosticLog.Information(
            "refresh.deferred_started",
            new
            {
                feedCount = targets.Length,
                RefreshConcurrencyLimit
            });
        try
        {
            var outcomes = await TaskConcurrency.WhenAllAsync(
                targets,
                RefreshConcurrencyLimit,
                DownloadFeedForDeferredBatchAsync,
                cancellationToken);
            var batchHasChanges = await HasMeaningfulDeferredChangesAsync(outcomes, cancellationToken);
            var completion = _refreshCoordinator.CompleteDeferredFetch(
                batchHasChanges,
                isCurrentArticleListEmpty: Articles.Count == 0,
                isForegroundBusy: IsBusy);
            NotifyRefreshStateChanged();

            switch (completion.Decision)
            {
                case DeferredFetchCompletionDecision.DiscardNoChanges:
                    await CommitMetadataOnlyDeferredOutcomesAsync(outcomes, cancellationToken);
                    DiagnosticLog.Information(
                        "refresh.deferred_completed_no_changes",
                        new
                        {
                            feedCount = targets.Length,
                            elapsedMilliseconds = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds
                        });
                    break;

                case DeferredFetchCompletionDecision.StagePending:
                    _pendingRefreshBatches.Add(new DeferredRefreshBatch(
                        outcomes,
                        DateTimeOffset.UtcNow,
                        NotifyNewArticles: true,
                        HasMeaningfulChanges: batchHasChanges));
                    NotifyRefreshStateChanged();
                    DiagnosticLog.Information(
                        "refresh.deferred_staged",
                        new
                        {
                            feedCount = targets.Length,
                            batchHasChanges,
                            pendingBatchCount = _pendingRefreshBatches.Count,
                            elapsedMilliseconds = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds
                        });
                    break;

                case DeferredFetchCompletionDecision.ApplyNow:
                    _pendingRefreshBatches.Add(new DeferredRefreshBatch(
                        outcomes,
                        DateTimeOffset.UtcNow,
                        NotifyNewArticles: true,
                        HasMeaningfulChanges: batchHasChanges));
                    DiagnosticLog.Information(
                        "refresh.deferred_applying_immediately",
                        new
                        {
                            feedCount = targets.Length,
                            completion.WasPromotedByUser,
                            elapsedMilliseconds = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds
                        });
                    await ApplyPendingRefreshBatchesAsync(
                        reloadArticles: true,
                        showStatusNotification: true,
                        deferIfUserOperating: !completion.WasPromotedByUser,
                        cancellationToken: cancellationToken);
                    break;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _refreshCoordinator.CancelDeferredFetch();
            NotifyRefreshStateChanged();
            DiagnosticLog.Information(
                "refresh.deferred_cancelled",
                new
                {
                    feedCount = targets.Length,
                    elapsedMilliseconds = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds
                });
        }
        catch (Exception exception)
        {
            _refreshCoordinator.CancelDeferredFetch();
            NotifyRefreshStateChanged();
            DiagnosticLog.Error(
                "refresh.deferred_failed",
                exception,
                new
                {
                    feedCount = targets.Length,
                    elapsedMilliseconds = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds
                });
        }
    }

    private DeferredRefreshTarget[] BuildEffectiveDeferredRefreshTargets()
    {
        var latestPendingByFeedId = new Dictionary<long, DownloadedFeedUpdate>();
        foreach (var batch in _pendingRefreshBatches)
        {
            foreach (var outcome in batch.Outcomes)
            {
                if (outcome.Update is { } update)
                {
                    latestPendingByFeedId[outcome.Snapshot.FeedId] = update;
                }
            }
        }

        var targets = new List<DeferredRefreshTarget>(Feeds.Count);
        foreach (var feed in Feeds)
        {
            var snapshot = FeedRefreshSnapshot.FromFeed(feed);
            if (latestPendingByFeedId.TryGetValue(feed.Id, out var pendingUpdate) &&
                string.Equals(pendingUpdate.Snapshot.Url, feed.Url, StringComparison.Ordinal))
            {
                snapshot = snapshot with
                {
                    SiteUrl = pendingUpdate.ParsedFeed?.SiteUri?.AbsoluteUri ?? snapshot.SiteUrl,
                    IconUrl = !string.IsNullOrEmpty(pendingUpdate.IconUrl) ? pendingUpdate.IconUrl : snapshot.IconUrl,
                    ETag = pendingUpdate.ETag,
                    LastModifiedAt = pendingUpdate.LastModifiedAt,
                    LastRefreshedAt = pendingUpdate.DownloadedAt,
                    SyncState = pendingUpdate.SyncState
                };
            }

            targets.Add(new DeferredRefreshTarget(
                snapshot,
                _feedRefreshVersions.GetValueOrDefault(feed.Id)));
        }

        return targets.ToArray();
    }

    private async Task<DeferredFeedDownloadOutcome> DownloadFeedForDeferredBatchAsync(
        DeferredRefreshTarget target,
        CancellationToken cancellationToken)
    {
        try
        {
            var update = await _refreshService.DownloadFeedUpdateAsync(target.Snapshot, cancellationToken);
            return new DeferredFeedDownloadOutcome(
                target.Snapshot,
                target.FeedRefreshVersion,
                update,
                update.OlderPagesError);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            DiagnosticLog.Error(
                "refresh.deferred_feed_failed",
                exception,
                new
                {
                    feedId = target.Snapshot.FeedId,
                    feedHost = HttpUri.TryCreate(target.Snapshot.Url)?.Host
                });
            return new DeferredFeedDownloadOutcome(
                target.Snapshot,
                target.FeedRefreshVersion,
                Update: null,
                Error: exception);
        }
    }

    private async Task<bool> HasMeaningfulDeferredChangesAsync(
        IReadOnlyList<DeferredFeedDownloadOutcome> outcomes,
        CancellationToken cancellationToken)
    {
        var pendingExternalIdsByFeed = new Dictionary<long, HashSet<string>>();
        var pendingIconUrlByFeed = new Dictionary<long, string>();
        var pendingErrorByFeed = new Dictionary<long, string?>();

        foreach (var batch in _pendingRefreshBatches)
        {
            foreach (var pendingOutcome in batch.Outcomes)
            {
                var feedId = pendingOutcome.Snapshot.FeedId;
                var effectiveError = pendingOutcome.Error ?? pendingOutcome.Update?.OlderPagesError;
                pendingErrorByFeed[feedId] = effectiveError is not null
                    ? GetRefreshErrorMessage(effectiveError)
                    : null;

                if (pendingOutcome.Update is { } pendingUpdate)
                {
                    if (!string.IsNullOrEmpty(pendingUpdate.IconUrl))
                    {
                        pendingIconUrlByFeed[feedId] = pendingUpdate.IconUrl;
                    }

                    if (!pendingUpdate.NotModified && pendingUpdate.ParsedFeed is { Articles.Count: > 0 } parsed)
                    {
                        if (!pendingExternalIdsByFeed.TryGetValue(feedId, out var ids))
                        {
                            ids = new HashSet<string>(StringComparer.Ordinal);
                            pendingExternalIdsByFeed[feedId] = ids;
                        }

                        foreach (var article in parsed.Articles)
                        {
                            ids.Add(article.ExternalId);
                        }
                    }
                }
            }
        }

        foreach (var outcome in outcomes)
        {
            var feedId = outcome.Snapshot.FeedId;
            var currentFeed = Feeds.FirstOrDefault(feed => feed.Id == feedId);
            if (currentFeed is null ||
                !string.Equals(currentFeed.Url, outcome.Snapshot.Url, StringComparison.Ordinal) ||
                _feedRefreshVersions.GetValueOrDefault(feedId) > outcome.FeedRefreshVersion)
            {
                continue;
            }

            var baselineError = pendingErrorByFeed.TryGetValue(feedId, out var stagedError)
                ? stagedError
                : _feedRefreshErrors.TryGetValue(feedId, out var currentError)
                    ? currentError
                    : currentFeed.LastRefreshError;
            var newErrorException = outcome.Error ?? outcome.Update?.OlderPagesError;
            var newError = newErrorException is not null ? GetRefreshErrorMessage(newErrorException) : null;
            if (!string.Equals(baselineError, newError, StringComparison.Ordinal))
            {
                return true;
            }

            if (outcome.Update is not { } update)
            {
                continue;
            }

            var baselineIconUrl = pendingIconUrlByFeed.TryGetValue(feedId, out var stagedIconUrl)
                ? stagedIconUrl
                : currentFeed.IconUrl;
            if (!string.IsNullOrEmpty(update.IconUrl) &&
                !string.Equals(baselineIconUrl, update.IconUrl, StringComparison.Ordinal))
            {
                return true;
            }

            if (!update.NotModified && update.ParsedFeed is { Articles.Count: > 0 } parsedFeed)
            {
                pendingExternalIdsByFeed.TryGetValue(feedId, out var stagedExternalIds);
                var candidateExternalIds = parsedFeed.Articles
                    .Select(article => article.ExternalId)
                    .Where(id => !string.IsNullOrEmpty(id) &&
                                 (stagedExternalIds is null || !stagedExternalIds.Contains(id)))
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                if (candidateExternalIds.Length > 0)
                {
                    var existingIds = await _repository.GetExistingArticleExternalIdsAsync(
                        feedId,
                        candidateExternalIds,
                        cancellationToken);
                    if (candidateExternalIds.Any(id => !existingIds.Contains(id)))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private async Task CommitMetadataOnlyDeferredOutcomesAsync(
        IReadOnlyList<DeferredFeedDownloadOutcome> outcomes,
        CancellationToken cancellationToken)
    {
        var updatedAny = false;
        foreach (var outcome in outcomes)
        {
            if (outcome.Update is not { } update)
            {
                continue;
            }

            var currentFeed = Feeds.FirstOrDefault(feed => feed.Id == outcome.Snapshot.FeedId);
            if (currentFeed is null ||
                !string.Equals(currentFeed.Url, outcome.Snapshot.Url, StringComparison.Ordinal) ||
                _feedRefreshVersions.GetValueOrDefault(outcome.Snapshot.FeedId) > outcome.FeedRefreshVersion)
            {
                continue;
            }

            try
            {
                await _refreshService.CommitDownloadedFeedUpdateAsync(
                    update,
                    verifyPreviousRefresh: false,
                    cancellationToken);
                currentFeed.LastRefreshedAt = update.DownloadedAt;
                currentFeed.ETag = update.ETag;
                currentFeed.LastModifiedAt = update.LastModifiedAt;
                currentFeed.SyncState = update.SyncState;
                updatedAny = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                DiagnosticLog.Warning(
                    "refresh.deferred_metadata_commit_failed",
                    new
                    {
                        feedId = currentFeed.Id,
                        error = exception.Message
                    });
            }
        }

        if (updatedAny)
        {
            OnPropertyChanged(nameof(LastRefreshedAt));
        }
    }

    private async Task ApplyPendingRefreshBatchesAsync(
        bool reloadArticles,
        bool showStatusNotification,
        bool deferIfUserOperating = false,
        CancellationToken cancellationToken = default)
    {
        await _pendingApplyLock.WaitAsync(cancellationToken);
        try
        {
            if (_pendingRefreshBatches.Count == 0)
            {
                _applyPendingWhenNotBusy = false;
                return;
            }

            if (deferIfUserOperating && _refreshCoordinator.IsUserOperating && Articles.Count > 0)
            {
                _applyPendingWhenNotBusy = false;
                if (_pendingRefreshBatches.Any(batch => batch.HasMeaningfulChanges))
                {
                    _refreshCoordinator.MarkPendingUpdate();
                    NotifyRefreshStateChanged();
                }
                else
                {
                    var metadataOutcomes = _pendingRefreshBatches
                        .SelectMany(batch => batch.Outcomes)
                        .ToArray();
                    _pendingRefreshBatches.Clear();
                    await CommitMetadataOnlyDeferredOutcomesAsync(metadataOutcomes, cancellationToken);
                    NotifyRefreshStateChanged();
                }

                return;
            }

            if (IsBusy)
            {
                if (!deferIfUserOperating)
                {
                    _applyPendingWhenNotBusy = true;
                }
                else if (_pendingRefreshBatches.Any(batch => batch.HasMeaningfulChanges))
                {
                    _refreshCoordinator.MarkPendingUpdate();
                    NotifyRefreshStateChanged();
                }
                else
                {
                    var metadataOutcomes = _pendingRefreshBatches
                        .SelectMany(batch => batch.Outcomes)
                        .ToArray();
                    _pendingRefreshBatches.Clear();
                    await CommitMetadataOnlyDeferredOutcomesAsync(metadataOutcomes, cancellationToken);
                    NotifyRefreshStateChanged();
                }

                return;
            }

            _applyPendingWhenNotBusy = false;
            _isApplyingPendingUpdates = true;
            NotifyRefreshStateChanged();
            var startedAt = Stopwatch.GetTimestamp();
            try
            {
                var batches = _pendingRefreshBatches.ToArray();
                _pendingRefreshBatches.Clear();

                var insertedArticleIds = new HashSet<long>();
                var newArticlesByFeed = new Dictionary<long, (string IconUrl, List<InsertedArticle> Articles)>();
                var finalFeedErrors = new Dictionary<long, (string FeedTitle, Exception? Error)>();
                var pendingCatchUpFeedIds = new HashSet<long>();
                var appliedFeedCount = 0;

                foreach (var batch in batches)
                {
                    foreach (var outcome in batch.Outcomes)
                    {
                        var currentFeed = Feeds.FirstOrDefault(feed => feed.Id == outcome.Snapshot.FeedId);
                        if (currentFeed is null ||
                            !string.Equals(currentFeed.Url, outcome.Snapshot.Url, StringComparison.Ordinal) ||
                            _feedRefreshVersions.GetValueOrDefault(outcome.Snapshot.FeedId) > outcome.FeedRefreshVersion)
                        {
                            continue;
                        }

                        appliedFeedCount++;

                        if (outcome.Update is { } update)
                        {
                            try
                            {
                                var result = await _refreshService.CommitDownloadedFeedUpdateAsync(
                                    update,
                                    verifyPreviousRefresh: false,
                                    cancellationToken);
                                foreach (var inserted in result.NewArticles)
                                {
                                    if (!insertedArticleIds.Add(inserted.Id) || !batch.NotifyNewArticles)
                                    {
                                        continue;
                                    }

                                    if (!newArticlesByFeed.TryGetValue(currentFeed.Id, out var bucket))
                                    {
                                        bucket = (result.FeedIconUrl, []);
                                        newArticlesByFeed[currentFeed.Id] = bucket;
                                    }
                                    else
                                    {
                                        bucket.IconUrl = result.FeedIconUrl;
                                        newArticlesByFeed[currentFeed.Id] = bucket;
                                    }

                                    bucket.Articles.Add(inserted);
                                }

                                var effectiveError = outcome.Error ?? result.OlderPagesError;
                                UpdateFeedRefreshError(currentFeed.Id, effectiveError);
                                finalFeedErrors[currentFeed.Id] = (currentFeed.Title, effectiveError);
                                if (effectiveError is null && result.HasPendingCatchUp)
                                {
                                    pendingCatchUpFeedIds.Add(currentFeed.Id);
                                }
                                else
                                {
                                    pendingCatchUpFeedIds.Remove(currentFeed.Id);
                                }
                            }
                            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch (Exception exception)
                            {
                                DiagnosticLog.Error(
                                    "refresh.deferred_commit_failed",
                                    exception,
                                    new
                                    {
                                        feedId = currentFeed.Id,
                                        feedHost = HttpUri.TryCreate(currentFeed.Url)?.Host
                                    });
                                UpdateFeedRefreshError(currentFeed.Id, exception);
                                finalFeedErrors[currentFeed.Id] = (currentFeed.Title, exception);
                                pendingCatchUpFeedIds.Remove(currentFeed.Id);
                            }
                        }
                        else
                        {
                            UpdateFeedRefreshError(currentFeed.Id, outcome.Error);
                            finalFeedErrors[currentFeed.Id] = (currentFeed.Title, outcome.Error);
                            pendingCatchUpFeedIds.Remove(currentFeed.Id);
                        }
                    }
                }

                if (appliedFeedCount == 0)
                {
                    return;
                }

                var selectedFeedIds = _selectedFeedIds.ToArray();
                var selectedGroupId = SelectedGroup?.Id;
                await ReloadFeedsAsync(
                    selectedFeedIds,
                    selectedGroupId,
                    cancellationToken,
                    preserveNavigationItems: true);
                if (reloadArticles)
                {
                    await ReloadArticlesAsync(cancellationToken, preserveSelectedArticle: true);
                }

                if (pendingCatchUpFeedIds.Count > 0)
                {
                    ScheduleCatchUpContinuation(pendingCatchUpFeedIds);
                }

                foreach (var (_, (iconUrl, articles)) in newArticlesByFeed)
                {
                    _notifications.ShowNewArticles(articles, iconUrl, cancellationToken);
                }

                var failures = finalFeedErrors.Values
                    .Where(entry => entry.Error is not null)
                    .Select(entry => new StatusNotificationDetail(
                        entry.FeedTitle,
                        GetRefreshErrorMessage(entry.Error!)))
                    .OrderBy(failure => failure.Title, StringComparer.CurrentCultureIgnoreCase)
                    .ToArray();

                if (showStatusNotification)
                {
                    ShowRefreshCompletionStatus(finalFeedErrors.Count, insertedArticleIds.Count, failures);
                }

                DiagnosticLog.MemorySnapshot(
                    "refresh.deferred_applied",
                    new
                    {
                        batchCount = batches.Length,
                        feedCount = finalFeedErrors.Count,
                        newArticleCount = insertedArticleIds.Count,
                        failureCount = failures.Length,
                        elapsedMilliseconds = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds
                    });
            }
            finally
            {
                _isApplyingPendingUpdates = false;
                NotifyRefreshStateChanged();
            }
        }
        finally
        {
            _pendingApplyLock.Release();
        }
    }

    private void ShowRefreshCompletionStatus(
        int feedCount,
        int newArticleCount,
        IReadOnlyList<StatusNotificationDetail> failures)
    {
        if (feedCount == 1 && failures.Count == 1)
        {
            ShowStatus(
                failures[0].Description,
                StatusNotificationSeverity.Error,
                _localization.GetString("FeedRefreshFailed"));
            return;
        }

        ShowStatus(
            failures.Count == 0
                ? _localization.FormatRefreshComplete(newArticleCount)
                : _localization.Format("RefreshPartialFailureSummary", newArticleCount, failures.Count),
            failures.Count == 0
                ? StatusNotificationSeverity.Success
                : StatusNotificationSeverity.Warning,
            failures.Count == 0
                ? null
                : _localization.GetString("RefreshPartialFailureTitle"),
            failures.Count == 0
                ? null
                : _localization.GetString("ViewDetails"),
            failures);
    }

    private void ApplyFeedRefreshErrors(IReadOnlyList<Feed> feeds)
    {
        var availableFeedIds = feeds.Select(feed => feed.Id).ToHashSet();
        foreach (var removedFeedId in _feedRefreshErrors.Keys
                     .Where(feedId => !availableFeedIds.Contains(feedId))
                     .ToArray())
        {
            _feedRefreshErrors.Remove(removedFeedId);
        }

        foreach (var feed in feeds)
        {
            if (_feedRefreshErrors.TryGetValue(feed.Id, out var error))
            {
                feed.LastRefreshError = error;
            }
        }
    }

    private string GetRefreshErrorMessage(Exception exception) =>
        string.IsNullOrWhiteSpace(exception.Message)
            ? _localization.GetString("UnknownRefreshError")
            : exception.Message.Trim();

    private void ShowStatus(
        string message,
        StatusNotificationSeverity severity = StatusNotificationSeverity.Informational,
        string? title = null,
        string? actionText = null,
        IReadOnlyList<StatusNotificationDetail>? details = null) =>
        StatusNotificationRequested?.Invoke(
            this,
            new StatusNotificationRequestedEventArgs(message, severity, title, actionText, details));

    private sealed record FeedRefreshOutcome(
        Feed Feed,
        FeedRefreshResult? Result,
        Exception? Error);

    private sealed record DeferredRefreshTarget(
        FeedRefreshSnapshot Snapshot,
        long FeedRefreshVersion);

    private sealed record DeferredFeedDownloadOutcome(
        FeedRefreshSnapshot Snapshot,
        long FeedRefreshVersion,
        DownloadedFeedUpdate? Update,
        Exception? Error);

    private sealed record DeferredRefreshBatch(
        IReadOnlyList<DeferredFeedDownloadOutcome> Outcomes,
        DateTimeOffset CompletedAt,
        bool NotifyNewArticles = true,
        bool HasMeaningfulChanges = true);
}

public sealed record SubscriptionImportResult(
    int ImportedCount,
    int SkippedCount,
    int FailedCount,
    IReadOnlyList<long> ImportedFeedIds);
