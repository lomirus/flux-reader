namespace FluxReader.Core.Services;

public enum AutoRefreshDecision
{
    Ignore,
    StartDeferredFetch
}

public enum ManualRefreshDecision
{
    Ignore,
    StartImmediateRefresh,
    PromoteActiveFetch,
    ApplyPendingNow,
    ApplyPendingNowAndKeepFetching
}

public enum DeferredFetchCompletionDecision
{
    DiscardNoChanges,
    StagePending,
    ApplyNow
}

public readonly record struct DeferredFetchCompletionOutcome(
    DeferredFetchCompletionDecision Decision,
    bool WasPromotedByUser);

public sealed class DeferredRefreshCoordinator
{
    public bool IsUserOperating { get; private set; }

    public bool IsDeferredFetching { get; private set; }

    public bool HasPendingUpdate { get; private set; }

    public bool IsActiveFetchPromoted { get; private set; }

    public bool IsRefreshIconSpinning(bool isForegroundBusy) =>
        isForegroundBusy || IsDeferredFetching;

    public bool ShouldShowPendingBadge(bool isForegroundBusy) =>
        HasPendingUpdate && !IsRefreshIconSpinning(isForegroundBusy);

    public bool CanTriggerManualRefresh(bool isForegroundBusy, bool isApplyingPending = false) =>
        !isForegroundBusy &&
        !isApplyingPending &&
        !(IsDeferredFetching && !HasPendingUpdate && IsActiveFetchPromoted);

    public bool SetUserOperating(bool isUserOperating, bool isForegroundBusy = false)
    {
        if (IsUserOperating == isUserOperating)
        {
            return false;
        }

        IsUserOperating = isUserOperating;
        if (!isUserOperating && !isForegroundBusy && HasPendingUpdate)
        {
            HasPendingUpdate = false;
            return true;
        }

        return false;
    }

    public AutoRefreshDecision BeginAutoRefresh(bool isForegroundBusy)
    {
        if (isForegroundBusy || IsDeferredFetching)
        {
            return AutoRefreshDecision.Ignore;
        }

        IsDeferredFetching = true;
        IsActiveFetchPromoted = false;
        return AutoRefreshDecision.StartDeferredFetch;
    }

    public ManualRefreshDecision RequestManualRefresh(bool isForegroundBusy, bool isApplyingPending = false)
    {
        if (isForegroundBusy || isApplyingPending)
        {
            return ManualRefreshDecision.Ignore;
        }

        if (HasPendingUpdate && !IsDeferredFetching)
        {
            HasPendingUpdate = false;
            return ManualRefreshDecision.ApplyPendingNow;
        }

        if (HasPendingUpdate && IsDeferredFetching)
        {
            HasPendingUpdate = false;
            return ManualRefreshDecision.ApplyPendingNowAndKeepFetching;
        }

        if (IsDeferredFetching)
        {
            if (IsActiveFetchPromoted)
            {
                return ManualRefreshDecision.Ignore;
            }

            IsActiveFetchPromoted = true;
            return ManualRefreshDecision.PromoteActiveFetch;
        }

        return ManualRefreshDecision.StartImmediateRefresh;
    }

    public DeferredFetchCompletionOutcome CompleteDeferredFetch(
        bool batchHasChanges,
        bool isCurrentArticleListEmpty = false,
        bool isForegroundBusy = false)
    {
        if (!IsDeferredFetching)
        {
            return new DeferredFetchCompletionOutcome(
                DeferredFetchCompletionDecision.DiscardNoChanges,
                WasPromotedByUser: false);
        }

        var wasPromoted = IsActiveFetchPromoted;
        IsDeferredFetching = false;
        IsActiveFetchPromoted = false;

        if (wasPromoted)
        {
            HasPendingUpdate = false;
            return new DeferredFetchCompletionOutcome(
                DeferredFetchCompletionDecision.ApplyNow,
                WasPromotedByUser: true);
        }

        if (!isForegroundBusy && (!IsUserOperating || isCurrentArticleListEmpty))
        {
            HasPendingUpdate = false;
            return new DeferredFetchCompletionOutcome(
                DeferredFetchCompletionDecision.ApplyNow,
                WasPromotedByUser: false);
        }

        if (batchHasChanges || HasPendingUpdate)
        {
            HasPendingUpdate = true;
            return new DeferredFetchCompletionOutcome(
                DeferredFetchCompletionDecision.StagePending,
                WasPromotedByUser: false);
        }

        return new DeferredFetchCompletionOutcome(
            DeferredFetchCompletionDecision.DiscardNoChanges,
            WasPromotedByUser: false);
    }

    public void CancelDeferredFetch()
    {
        IsDeferredFetching = false;
        IsActiveFetchPromoted = false;
    }

    public void MarkPendingUpdate() => HasPendingUpdate = true;

    public bool ConsumePendingUpdate()
    {
        if (!HasPendingUpdate)
        {
            return false;
        }

        HasPendingUpdate = false;
        return true;
    }

    public void ClearPendingUpdate() => HasPendingUpdate = false;
}
