namespace FluxReader.Core.Models;

public sealed record FeedSyncState(
    string? LatestEntryId = null,
    Uri? LatestArchiveUri = null,
    bool CatchUpPending = false,
    int PageBudget = 0,
    bool PageLimitReached = false,
    Uri? PendingArchiveHead = null,
    Uri? NextArchiveUri = null);
