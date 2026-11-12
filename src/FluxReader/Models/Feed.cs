using CommunityToolkit.Mvvm.ComponentModel;
using FluxReader.Core.Models;

namespace FluxReader.Models;

public sealed partial class Feed : ObservableObject
{
    public long Id { get; init; }

    public required string Url { get; init; }

    public long? GroupId { get; init; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UnreadDisplay))]
    public partial string Title { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SiteUrl { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Description { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string IconUrl { get; set; } = string.Empty;

    [ObservableProperty]
    public partial DateTimeOffset? LastRefreshedAt { get; set; }

    [ObservableProperty]
    public partial string? LastRefreshError { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UnreadDisplay))]
    public partial int UnreadCount { get; set; }

    public string? ETag { get; internal set; }

    public DateTimeOffset? LastModifiedAt { get; internal set; }
    public FeedSyncState? SyncState { get; internal set; }

    public string UnreadDisplay => UnreadCount == 0 ? string.Empty : UnreadCount.ToString();
}
