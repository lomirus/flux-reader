namespace FluxReader.Core.Models;

public sealed record FeedSyncState(
    string? LatestEntryId = null,
    IReadOnlyList<string>? CheckpointEntryIds = null,
    Uri? LatestArchiveUri = null,
    bool CatchUpPending = false,
    int PageBudget = 0,
    Uri? PendingArchiveHead = null,
    Uri? NextArchiveUri = null,
    DateTimeOffset? CatchUpStartedAt = null);
