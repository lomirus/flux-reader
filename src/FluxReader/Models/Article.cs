using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using FluxReader.Core.Services;
using FluxReader.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace FluxReader.Models;

public sealed partial class Article : ObservableObject
{
    private const int MaximumListPreviewLength = 256;
    private string? _listPreview;
    private int _avatarLoadVersion;
    private string? _loadedAvatarUrl;
    private ImageSource? _authorAvatarSource;

    public long Id { get; init; }

    public long FeedId { get; init; }

    public required string ExternalId { get; init; }

    public required string FeedTitle { get; init; }

    public FeedNavigationItem? FeedNavigationItem { get; set; }

    public required string Title { get; init; }

    public required string Link { get; init; }

    public required string Author { get; init; }

    public string AuthorAvatarUrl
    {
        get;
        set
        {
            var normalized = value ?? string.Empty;
            if (string.Equals(field, normalized, StringComparison.Ordinal))
            {
                return;
            }

            field = normalized;
            _loadedAvatarUrl = null;
            Interlocked.Increment(ref _avatarLoadVersion);
            AuthorAvatarSource = null;
            OnPropertyChanged(nameof(HasAuthorAvatar));
            OnPropertyChanged(nameof(SubtitleVisibility));
            OnPropertyChanged(nameof(SubtitleText));
        }
    } = string.Empty;

    public DateTimeOffset? PublishedAt { get; init; }

    public required string Summary { get; init; }

    public required string Content { get; init; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SubtitleVisibility))]
    [NotifyPropertyChangedFor(nameof(SubtitleText))]
    public partial bool ShowFeedTitle { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UnreadGlyph))]
    public partial bool IsRead { get; set; }

    public bool HasAuthorAvatar => !string.IsNullOrWhiteSpace(AuthorAvatarUrl);

    public ImageSource? AuthorAvatarSource
    {
        get
        {
            EnsureAuthorAvatarLoaded();
            return _authorAvatarSource;
        }
        private set
        {
            if (SetProperty(ref _authorAvatarSource, value))
            {
                OnPropertyChanged(nameof(AuthorAvatarVisibility));
                OnPropertyChanged(nameof(FeedIconVisibility));
            }
        }
    }

    public Visibility AuthorAvatarVisibility
    {
        get
        {
            EnsureAuthorAvatarLoaded();
            return _authorAvatarSource is null ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    public Visibility FeedIconVisibility
    {
        get
        {
            EnsureAuthorAvatarLoaded();
            return _authorAvatarSource is null ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    public Visibility SubtitleVisibility =>
        ShowFeedTitle || (HasAuthorAvatar && !string.IsNullOrWhiteSpace(Author))
            ? Visibility.Visible
            : Visibility.Collapsed;

    public string SubtitleText
    {
        get
        {
            var hasAuthor = HasAuthorAvatar && !string.IsNullOrWhiteSpace(Author);
            if (ShowFeedTitle && hasAuthor)
            {
                return $"{Author}  ·  {FeedTitle}";
            }

            return ShowFeedTitle ? FeedTitle : Author;
        }
    }

    public string PublishedDisplay => PublishedAt?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) ?? string.Empty;

    public string Byline
    {
        get
        {
            var parts = new[] { Author, FeedTitle, PublishedDisplay }
                .Where(value => !string.IsNullOrWhiteSpace(value));
            return string.Join("  ·  ", parts);
        }
    }

    public string DisplayContent => string.IsNullOrWhiteSpace(Content) ? Summary : Content;

    public Uri? ContentBaseUri => HttpUri.TryCreate(Link);

    public string ListPreview => _listPreview ??= ArticleContentParser.CreatePreviewText(
        Summary,
        Content,
        MaximumListPreviewLength);

    public string UnreadGlyph => IsRead ? string.Empty : "●";

    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(PublishedDisplay));
        OnPropertyChanged(nameof(Byline));
    }

    public void EnsureAuthorAvatarLoaded()
    {
        if (string.IsNullOrEmpty(AuthorAvatarUrl) ||
            string.Equals(_loadedAvatarUrl, AuthorAvatarUrl, StringComparison.Ordinal))
        {
            return;
        }

        _loadedAvatarUrl = AuthorAvatarUrl;
        _ = LoadAuthorAvatarAsync(AuthorAvatarUrl);
    }

    private async Task LoadAuthorAvatarAsync(string avatarUrl)
    {
        var version = Interlocked.Increment(ref _avatarLoadVersion);
        var source = await IconImageLoader.LoadAsync(avatarUrl);
        if (version == Volatile.Read(ref _avatarLoadVersion))
        {
            AuthorAvatarSource = source;
        }
    }
}
