using FluxReader.Core.Services;

namespace FluxReader.Core.Tests;

[TestClass]
public sealed class DeferredRefreshCoordinatorTests
{
    [TestMethod]
    public void BeginAutoRefresh_StartsDeferredFetch_WhenUserIsNotOperating_AndAppliesOnCompletion()
    {
        var coordinator = new DeferredRefreshCoordinator();

        var decision = coordinator.BeginAutoRefresh(isForegroundBusy: false);

        Assert.AreEqual(AutoRefreshDecision.StartDeferredFetch, decision);
        Assert.IsTrue(coordinator.IsDeferredFetching);
        Assert.IsFalse(coordinator.HasPendingUpdate);

        var completion = coordinator.CompleteDeferredFetch(batchHasChanges: true);

        Assert.AreEqual(DeferredFetchCompletionDecision.ApplyNow, completion.Decision);
        Assert.IsFalse(completion.WasPromotedByUser);
        Assert.IsFalse(coordinator.IsDeferredFetching);
        Assert.IsFalse(coordinator.HasPendingUpdate);
    }

    [TestMethod]
    public void CompleteDeferredFetch_StagesPending_WhenStartedInBackgroundAndUserReturnsBeforeCompletion()
    {
        var coordinator = new DeferredRefreshCoordinator();
        Assert.AreEqual(
            AutoRefreshDecision.StartDeferredFetch,
            coordinator.BeginAutoRefresh(isForegroundBusy: false));

        // User brings the window to foreground while the background fetch is in flight
        Assert.IsFalse(coordinator.SetUserOperating(true));

        var completion = coordinator.CompleteDeferredFetch(batchHasChanges: true);

        Assert.AreEqual(DeferredFetchCompletionDecision.StagePending, completion.Decision);
        Assert.IsFalse(completion.WasPromotedByUser);
        Assert.IsFalse(coordinator.IsDeferredFetching);
        Assert.IsTrue(coordinator.HasPendingUpdate);
        Assert.IsTrue(coordinator.ShouldShowPendingBadge(isForegroundBusy: false));
    }

    [TestMethod]
    public void CompleteDeferredFetch_DiscardsWithoutBadge_WhenStartedInBackgroundWithNoChangesAndUserReturns()
    {
        var coordinator = new DeferredRefreshCoordinator();
        Assert.AreEqual(
            AutoRefreshDecision.StartDeferredFetch,
            coordinator.BeginAutoRefresh(isForegroundBusy: false));

        Assert.IsFalse(coordinator.SetUserOperating(true));

        var completion = coordinator.CompleteDeferredFetch(batchHasChanges: false);

        Assert.AreEqual(DeferredFetchCompletionDecision.DiscardNoChanges, completion.Decision);
        Assert.IsFalse(coordinator.HasPendingUpdate);
        Assert.IsFalse(coordinator.ShouldShowPendingBadge(isForegroundBusy: false));
    }

    [TestMethod]
    public void BeginAutoRefresh_StartsDeferredFetch_WhenUserIsOperating()
    {
        var coordinator = new DeferredRefreshCoordinator();
        coordinator.SetUserOperating(true);

        var decision = coordinator.BeginAutoRefresh(isForegroundBusy: false);

        Assert.AreEqual(AutoRefreshDecision.StartDeferredFetch, decision);
        Assert.IsTrue(coordinator.IsDeferredFetching);
        Assert.IsTrue(coordinator.IsRefreshIconSpinning(isForegroundBusy: false));
        Assert.IsFalse(coordinator.ShouldShowPendingBadge(isForegroundBusy: false));
        Assert.IsTrue(coordinator.CanTriggerManualRefresh(isForegroundBusy: false));
    }

    [TestMethod]
    public void CompleteDeferredFetch_StagesPendingAndShowsBadge_WhenChangesExist()
    {
        var coordinator = new DeferredRefreshCoordinator();
        coordinator.SetUserOperating(true);
        coordinator.BeginAutoRefresh(isForegroundBusy: false);

        var outcome = coordinator.CompleteDeferredFetch(batchHasChanges: true);

        Assert.AreEqual(DeferredFetchCompletionDecision.StagePending, outcome.Decision);
        Assert.IsFalse(outcome.WasPromotedByUser);
        Assert.IsFalse(coordinator.IsDeferredFetching);
        Assert.IsTrue(coordinator.HasPendingUpdate);
        Assert.IsFalse(coordinator.IsRefreshIconSpinning(isForegroundBusy: false));
        Assert.IsTrue(coordinator.ShouldShowPendingBadge(isForegroundBusy: false));
        Assert.IsTrue(coordinator.CanTriggerManualRefresh(isForegroundBusy: false));
    }

    [TestMethod]
    public void CompleteDeferredFetch_DiscardsWithoutBadge_WhenNoChangesAndNothingPending()
    {
        var coordinator = new DeferredRefreshCoordinator();
        coordinator.SetUserOperating(true);
        coordinator.BeginAutoRefresh(isForegroundBusy: false);

        var outcome = coordinator.CompleteDeferredFetch(batchHasChanges: false);

        Assert.AreEqual(DeferredFetchCompletionDecision.DiscardNoChanges, outcome.Decision);
        Assert.IsFalse(coordinator.HasPendingUpdate);
        Assert.IsFalse(coordinator.ShouldShowPendingBadge(isForegroundBusy: false));
    }

    [TestMethod]
    public void RequestManualRefresh_DuringFirstDeferredFetch_PromotesFetchToApplyOnCompletion()
    {
        var coordinator = new DeferredRefreshCoordinator();
        coordinator.SetUserOperating(true);
        coordinator.BeginAutoRefresh(isForegroundBusy: false);

        var manualDecision = coordinator.RequestManualRefresh(isForegroundBusy: false);

        Assert.AreEqual(ManualRefreshDecision.PromoteActiveFetch, manualDecision);
        Assert.IsTrue(coordinator.IsActiveFetchPromoted);
        Assert.IsFalse(coordinator.CanTriggerManualRefresh(isForegroundBusy: false));
        Assert.AreEqual(
            ManualRefreshDecision.Ignore,
            coordinator.RequestManualRefresh(isForegroundBusy: false));

        var completion = coordinator.CompleteDeferredFetch(batchHasChanges: false);

        Assert.AreEqual(DeferredFetchCompletionDecision.ApplyNow, completion.Decision);
        Assert.IsTrue(completion.WasPromotedByUser);
        Assert.IsFalse(coordinator.IsDeferredFetching);
        Assert.IsFalse(coordinator.HasPendingUpdate);
        Assert.IsFalse(coordinator.IsActiveFetchPromoted);
    }

    [TestMethod]
    public void RequestManualRefresh_WhenPendingAndIdle_AppliesPendingDirectly()
    {
        var coordinator = new DeferredRefreshCoordinator();
        coordinator.SetUserOperating(true);
        coordinator.BeginAutoRefresh(isForegroundBusy: false);
        coordinator.CompleteDeferredFetch(batchHasChanges: true);

        var manualDecision = coordinator.RequestManualRefresh(isForegroundBusy: false);

        Assert.AreEqual(ManualRefreshDecision.ApplyPendingNow, manualDecision);
        Assert.IsFalse(coordinator.HasPendingUpdate);
        Assert.IsFalse(coordinator.ShouldShowPendingBadge(isForegroundBusy: false));
    }

    [TestMethod]
    public void RequestManualRefresh_DuringSecondDeferredFetch_AppliesFirstBatchAndWaitsAfterSecondBatch()
    {
        var coordinator = new DeferredRefreshCoordinator();
        coordinator.SetUserOperating(true);

        // Batch 1 completes with pending updates
        coordinator.BeginAutoRefresh(isForegroundBusy: false);
        coordinator.CompleteDeferredFetch(batchHasChanges: true);

        // Batch 2 begins: icon spins and badge hides while fetching
        var secondAutoDecision = coordinator.BeginAutoRefresh(isForegroundBusy: false);
        Assert.AreEqual(AutoRefreshDecision.StartDeferredFetch, secondAutoDecision);
        Assert.IsTrue(coordinator.IsRefreshIconSpinning(isForegroundBusy: false));
        Assert.IsFalse(coordinator.ShouldShowPendingBadge(isForegroundBusy: false));
        Assert.IsTrue(coordinator.CanTriggerManualRefresh(isForegroundBusy: false));

        // User clicks refresh during Batch 2 -> apply Batch 1 immediately, keep Batch 2 unpromoted
        var manualDecision = coordinator.RequestManualRefresh(isForegroundBusy: false);
        Assert.AreEqual(ManualRefreshDecision.ApplyPendingNowAndKeepFetching, manualDecision);
        Assert.IsFalse(coordinator.HasPendingUpdate);
        Assert.IsTrue(coordinator.IsDeferredFetching);
        Assert.IsFalse(coordinator.IsActiveFetchPromoted);
        Assert.IsTrue(coordinator.CanTriggerManualRefresh(isForegroundBusy: false));

        // Batch 2 completes while user is still operating -> waits for user again
        var secondCompletion = coordinator.CompleteDeferredFetch(batchHasChanges: true);
        Assert.AreEqual(DeferredFetchCompletionDecision.StagePending, secondCompletion.Decision);
        Assert.IsTrue(coordinator.HasPendingUpdate);
        Assert.IsTrue(coordinator.ShouldShowPendingBadge(isForegroundBusy: false));
    }

    [TestMethod]
    public void RequestManualRefresh_SecondClickDuringSecondFetch_PromotesSecondBatch()
    {
        var coordinator = new DeferredRefreshCoordinator();
        coordinator.SetUserOperating(true);
        coordinator.BeginAutoRefresh(isForegroundBusy: false);
        coordinator.CompleteDeferredFetch(batchHasChanges: true);
        coordinator.BeginAutoRefresh(isForegroundBusy: false);

        Assert.AreEqual(
            ManualRefreshDecision.ApplyPendingNowAndKeepFetching,
            coordinator.RequestManualRefresh(isForegroundBusy: false));
        Assert.AreEqual(
            ManualRefreshDecision.PromoteActiveFetch,
            coordinator.RequestManualRefresh(isForegroundBusy: false));

        var completion = coordinator.CompleteDeferredFetch(batchHasChanges: true);
        Assert.AreEqual(DeferredFetchCompletionDecision.ApplyNow, completion.Decision);
        Assert.IsTrue(completion.WasPromotedByUser);
    }

    [TestMethod]
    public void SetUserOperatingFalse_FlushesPendingUpdatesImmediately()
    {
        var coordinator = new DeferredRefreshCoordinator();
        coordinator.SetUserOperating(true);
        coordinator.BeginAutoRefresh(isForegroundBusy: false);
        coordinator.CompleteDeferredFetch(batchHasChanges: true);

        var shouldApply = coordinator.SetUserOperating(false);

        Assert.IsTrue(shouldApply);
        Assert.IsFalse(coordinator.HasPendingUpdate);
        Assert.IsFalse(coordinator.SetUserOperating(false));
    }

    [TestMethod]
    public void CompleteDeferredFetch_AppliesImmediately_WhenUserStoppedOperatingDuringFetch()
    {
        var coordinator = new DeferredRefreshCoordinator();
        coordinator.SetUserOperating(true);
        coordinator.BeginAutoRefresh(isForegroundBusy: false);

        Assert.IsFalse(coordinator.SetUserOperating(false));
        var completion = coordinator.CompleteDeferredFetch(batchHasChanges: true);

        Assert.AreEqual(DeferredFetchCompletionDecision.ApplyNow, completion.Decision);
        Assert.IsFalse(completion.WasPromotedByUser);
        Assert.IsFalse(coordinator.HasPendingUpdate);
    }

    [TestMethod]
    public void CompleteDeferredFetch_RemainsDeferred_WhenUserLeavesAndReturnsBeforeFetchCompletes()
    {
        var coordinator = new DeferredRefreshCoordinator();
        coordinator.SetUserOperating(true);
        coordinator.BeginAutoRefresh(isForegroundBusy: false);

        Assert.IsFalse(coordinator.SetUserOperating(false));
        Assert.IsFalse(coordinator.SetUserOperating(true));

        var completion = coordinator.CompleteDeferredFetch(batchHasChanges: true);

        Assert.AreEqual(DeferredFetchCompletionDecision.StagePending, completion.Decision);
        Assert.IsTrue(coordinator.HasPendingUpdate);
    }

    [TestMethod]
    public void CompleteDeferredFetch_KeepsPending_WhenSecondBatchHasNoChangesButFirstBatchIsStillPending()
    {
        var coordinator = new DeferredRefreshCoordinator();
        coordinator.SetUserOperating(true);
        coordinator.BeginAutoRefresh(isForegroundBusy: false);
        coordinator.CompleteDeferredFetch(batchHasChanges: true);

        coordinator.BeginAutoRefresh(isForegroundBusy: false);
        var secondCompletion = coordinator.CompleteDeferredFetch(batchHasChanges: false);

        Assert.AreEqual(DeferredFetchCompletionDecision.StagePending, secondCompletion.Decision);
        Assert.IsTrue(coordinator.HasPendingUpdate);
    }

    [TestMethod]
    public void ConsumePendingUpdate_ClearsPendingStateForViewSwitch()
    {
        var coordinator = new DeferredRefreshCoordinator();
        coordinator.SetUserOperating(true);
        coordinator.BeginAutoRefresh(isForegroundBusy: false);
        coordinator.CompleteDeferredFetch(batchHasChanges: true);

        Assert.IsTrue(coordinator.ConsumePendingUpdate());
        Assert.IsFalse(coordinator.HasPendingUpdate);
        Assert.IsFalse(coordinator.ConsumePendingUpdate());
    }

    [TestMethod]
    public void RequestManualRefresh_IgnoresClicksWhileApplyingPendingUpdates()
    {
        var coordinator = new DeferredRefreshCoordinator();
        coordinator.SetUserOperating(true);
        coordinator.BeginAutoRefresh(isForegroundBusy: false);
        coordinator.CompleteDeferredFetch(batchHasChanges: true);

        Assert.IsFalse(coordinator.CanTriggerManualRefresh(isForegroundBusy: false, isApplyingPending: true));
        Assert.AreEqual(
            ManualRefreshDecision.Ignore,
            coordinator.RequestManualRefresh(isForegroundBusy: false, isApplyingPending: true));
        Assert.IsTrue(coordinator.HasPendingUpdate);
    }

    [TestMethod]
    public void BeginAutoRefresh_StartsDeferredFetch_WhenCurrentArticleListIsEmpty()
    {
        var coordinator = new DeferredRefreshCoordinator();
        coordinator.SetUserOperating(true);

        var decision = coordinator.BeginAutoRefresh(isForegroundBusy: false);

        Assert.AreEqual(AutoRefreshDecision.StartDeferredFetch, decision);
        Assert.IsTrue(coordinator.IsDeferredFetching);
        Assert.IsFalse(coordinator.HasPendingUpdate);

        // If user switched to a non-empty feed before fetch finishes, changes stay staged
        var completion = coordinator.CompleteDeferredFetch(
            batchHasChanges: true,
            isCurrentArticleListEmpty: false);

        Assert.AreEqual(DeferredFetchCompletionDecision.StagePending, completion.Decision);
        Assert.IsTrue(coordinator.HasPendingUpdate);
    }

    [TestMethod]
    public void CompleteDeferredFetch_AppliesImmediately_WhenCurrentArticleListBecameEmpty()
    {
        var coordinator = new DeferredRefreshCoordinator();
        coordinator.SetUserOperating(true);
        coordinator.BeginAutoRefresh(isForegroundBusy: false);

        var completion = coordinator.CompleteDeferredFetch(
            batchHasChanges: true,
            isCurrentArticleListEmpty: true);

        Assert.AreEqual(DeferredFetchCompletionDecision.ApplyNow, completion.Decision);
        Assert.IsFalse(completion.WasPromotedByUser);
        Assert.IsFalse(coordinator.HasPendingUpdate);
    }

    [TestMethod]
    public void SetUserOperatingFalse_KeepsPending_WhenForegroundBusy()
    {
        var coordinator = new DeferredRefreshCoordinator();
        coordinator.SetUserOperating(true);
        coordinator.BeginAutoRefresh(isForegroundBusy: false);
        coordinator.CompleteDeferredFetch(batchHasChanges: true);

        var shouldApply = coordinator.SetUserOperating(false, isForegroundBusy: true);

        Assert.IsFalse(shouldApply);
        Assert.IsTrue(coordinator.HasPendingUpdate);
        Assert.IsFalse(coordinator.IsUserOperating);

        // Returning before busy completes preserves pending state without applying
        Assert.IsFalse(coordinator.SetUserOperating(true, isForegroundBusy: true));
        Assert.IsTrue(coordinator.HasPendingUpdate);
        Assert.IsTrue(coordinator.ShouldShowPendingBadge(isForegroundBusy: false));
    }

    [TestMethod]
    public void CompleteDeferredFetch_StagesPending_WhenUnpromotedBackgroundFetchFinishesWhileBusy()
    {
        var coordinator = new DeferredRefreshCoordinator();
        coordinator.BeginAutoRefresh(isForegroundBusy: false);

        var completion = coordinator.CompleteDeferredFetch(
            batchHasChanges: true,
            isCurrentArticleListEmpty: false,
            isForegroundBusy: true);

        Assert.AreEqual(DeferredFetchCompletionDecision.StagePending, completion.Decision);
        Assert.IsFalse(completion.WasPromotedByUser);
        Assert.IsTrue(coordinator.HasPendingUpdate);
    }

    [TestMethod]
    public void MarkPendingUpdate_ShowsPendingBadgeWhenIdle()
    {
        var coordinator = new DeferredRefreshCoordinator();
        coordinator.SetUserOperating(true);

        coordinator.MarkPendingUpdate();

        Assert.IsTrue(coordinator.HasPendingUpdate);
        Assert.IsTrue(coordinator.ShouldShowPendingBadge(isForegroundBusy: false));
    }
}
