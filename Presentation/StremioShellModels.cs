using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Stremio.Account;
using Stremio.Addons;
using Windows.ApplicationModel.Resources;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media;

namespace Stremio.Presentation;

public sealed class StremioHomeCatalogRowViewModel
{
    public StremioHomeCatalogRowViewModel(StremioHomeCatalogRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        Route = row.Route;
        Items = new ObservableCollection<StremioMediaCard>(
            row.Items.Select(item => new StremioMediaCard(item)));
    }

    public StremioCatalogRoute Route { get; }

    public ObservableCollection<StremioMediaCard> Items { get; }

    public string Heading
    {
        get
        {
            string catalogName = string.IsNullOrWhiteSpace(Route.Name)
                ? Route.Id
                : Route.Name;
            return $"{catalogName} - {ShellText.ContentType(Route.Type)}";
        }
    }

    public string SeeAllAutomationName =>
        ShellText.Format("SeeAllCatalogFormat", "See all {0}", Heading);
}

public sealed class StremioMediaCard : INotifyPropertyChanged, IStremioAccountMediaCard
{
    private double progress;
    private bool isInLibrary;
    private int notificationCount;

    public StremioMediaCard(AddonMetaPreview metadata)
    {
        Metadata = metadata;
        CreatedAt = DateTimeOffset.UtcNow;
        ModifiedAt = CreatedAt;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public AddonMetaPreview Metadata { get; private set; }

    public void UpdateMetadata(AddonMetaPreview metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        Metadata = metadata;
        OnPropertyChanged(nameof(Metadata));
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Description));
    }

    public string Id => Metadata.Id;

    public string Type => Metadata.Type;

    public string Name => Metadata.Name;

    public string Description => Metadata.Description;

    public string ReleaseInfo => Metadata.ReleaseInfo;

    public string Runtime => Metadata.Runtime;

    public string RatingText => Metadata.Rating is double rating
        ? rating.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
        : "";

    public double Progress
    {
        get => progress;
        set => SetField(ref progress, Math.Clamp(value, 0, 100));
    }

    public string ResumeVideoId { get; set; } = "";

    public TimeSpan ResumePosition { get; set; }

    public TimeSpan ResumeDuration { get; set; }

    public TimeSpan TimeWatched { get; set; }

    public TimeSpan OverallTimeWatched { get; set; }

    public int TimesWatched { get; set; }

    public bool FlaggedWatched { get; set; }

    public bool NoNotifications { get; set; }

    public DateTimeOffset? LastWatched { get; set; }

    public int NotificationCount
    {
        get => notificationCount;
        set
        {
            int next = Math.Clamp(value, 0, 99);
            if (notificationCount == next)
                return;
            notificationCount = next;
            OnPropertyChanged(nameof(NotificationCount));
            OnPropertyChanged(nameof(NotificationText));
            OnPropertyChanged(nameof(NotificationVisibility));
        }
    }

    public string NotificationText => NotificationCount.ToString(
        System.Globalization.CultureInfo.CurrentCulture);

    public Visibility NotificationVisibility => NotificationCount > 0
        ? Visibility.Visible
        : Visibility.Collapsed;

    public string WatchedField { get; set; } = "";

    public string BehaviorHintsJson { get; set; } = "{}";

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ModifiedAt { get; set; }

    public bool IsInLibrary
    {
        get => isInLibrary;
        set => SetField(ref isInLibrary, value);
    }

    public string LibraryActionText => IsInLibrary
        ? ShellText.Get("RemoveFromLibrary", "Remove from library")
        : ShellText.Get("AddToLibrary", "Add to library");

    public void RefreshLibraryAction() =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LibraryActionText)));

    private void OnPropertyChanged(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        if (name == nameof(IsInLibrary))
            RefreshLibraryAction();
    }
}

public sealed class StremioStreamCard
{
    private readonly AddonStreamDisplay display;

    public StremioStreamCard(AddonStreamResult result)
    {
        Result = result;
        display = AddonStreamDisplay.Create(result.ProviderName, result.Stream);
    }

    public AddonStreamResult Result { get; }

    public string ProviderName => Result.ProviderName;

    public string ProviderKey => Result.Addon.StreamProviderKey;

    public string ProviderAddonId => Result.Addon.StreamProviderAddonId;

    public string SourceLabel => display.SourceLabel;

    public string Title => display.Title;

    public string TechnicalSummary => display.Details;
    public string CompactTechnicalSummary => display.CompactDetails;
    public string FullDescription => string.Join(Environment.NewLine, SourceLabel, Title, TechnicalSummary);
}

public sealed class StremioAddonCard
{
    public StremioAddonCard(AddonDescriptor descriptor, bool isInstalled = true)
    {
        Descriptor = descriptor;
        IsInstalled = isInstalled;
    }

    public AddonDescriptor Descriptor { get; }

    public bool IsInstalled { get; }

    public string Name => Descriptor.Manifest.Name;

    public string Version => "v." + Descriptor.Manifest.Version;

    public string Description => Descriptor.Manifest.Description;

    public string ContentTypes
    {
        get
        {
            string[] types = Descriptor.Manifest.Types
                .Select(ShellText.ContentType)
                .ToArray();
            return types.Length switch
            {
                0 => string.Empty,
                1 => types[0],
                2 => $"{types[0]} & {types[1]}",
                _ => $"{string.Join(", ", types[..^1])} & {types[^1]}",
            };
        }
    }

    public string ActionText => IsInstalled
        ? ShellText.Get("UninstallAction", "Uninstall")
        : Descriptor.Manifest.IsConfigurationRequired
            ? ShellText.Get("ConfigureAction", "Configure")
            : ShellText.Get("InstallAction", "Install");

    public bool CanAction => !IsInstalled || !Descriptor.IsProtected;

    public Visibility ConfigureVisibility => Descriptor.Manifest.IsConfigurable &&
        (IsInstalled || !Descriptor.Manifest.IsConfigurationRequired)
            ? Visibility.Visible
            : Visibility.Collapsed;

    // A protected installed addon has neither button enabled.
    public bool HasFocusableButton => CanAction || ConfigureVisibility == Visibility.Visible;

    public Visibility LogoPlaceholderVisibility => Descriptor.Manifest.LogoUri is null
        ? Visibility.Visible
        : Visibility.Collapsed;
}

public sealed record StremioSeasonOption(int Number)
{
    public string Label => Number == 0
        ? ShellText.Get("SeasonSpecials", "Specials")
        : ShellText.Format("SeasonNumberFormat", "Season {0}", Number);

    // Narrator names a data-bound picker item after ToString, so it reads the full label even when the closed picker trims it.
    public override string ToString() => Label;
}

public sealed class StremioEpisodeCard : INotifyPropertyChanged
{
    private readonly Func<Uri, Task<ImageSource?>> loadThumbnail;
    private ImageSource? thumbnailSource;
    private bool thumbnailRequested;
    private int thumbnailVersion;

    /// <param name="loadThumbnail">
    /// Loads the thumbnail through the bounded image path; null when it
    /// failed. Not used for a concealed (blurred) thumbnail.
    /// </param>
    public StremioEpisodeCard(
        AddonVideo video,
        Func<Uri, Task<ImageSource?>> loadThumbnail,
        bool isWatched = false,
        bool concealUnwatchedImage = false)
    {
        ArgumentNullException.ThrowIfNull(loadThumbnail);
        Video = video;
        this.loadThumbnail = loadThumbnail;
        IsWatched = isWatched;
        ConcealUnwatchedImage = concealUnwatchedImage;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public AddonVideo Video { get; }

    public bool IsWatched { get; }

    public bool ConcealUnwatchedImage { get; }

    public string Title => string.IsNullOrWhiteSpace(Video.Title)
        ? ShellText.Format("EpisodeNumberFormat", "Episode {0}", Video.Episode ?? 0)
        : Video.Title;

    public string EpisodeLabel => Video.Episode is int episode
        ? $"E{episode:00}"
        : ShellText.Get("EpisodeLabel", "Episode");

    public string ReleaseText => Video.Released?.ToString("d MMM yyyy", System.Globalization.CultureInfo.CurrentCulture) ?? "";

    // x:Bind reads it when the list realizes the row, so only shown episodes download.
    public ImageSource? ThumbnailSource
    {
        get
        {
            if (!thumbnailRequested && Video.ThumbnailUri is Uri uri)
            {
                thumbnailRequested = true;
                _ = LoadThumbnailAsync(uri, thumbnailVersion);
            }
            return thumbnailSource;
        }
    }

    public Visibility WatchedVisibility => IsWatched
        ? Visibility.Visible
        : Visibility.Collapsed;

    public Visibility UnwatchedVisibility => IsWatched
        ? Visibility.Collapsed
        : Visibility.Visible;

    public string WatchedActionText => IsWatched
        ? ShellText.Get("MarkEpisodeUnwatched", "Mark episode unwatched")
        : ShellText.Get("MarkEpisodeWatched", "Mark episode watched");

    /// <summary>
    /// The list recycles the row: the image is dropped, and loaded again when
    /// a row shows the episode. No change is raised; nothing shows it now.
    /// </summary>
    public void ReleaseThumbnail()
    {
        thumbnailVersion++;
        thumbnailRequested = false;
        thumbnailSource = null;
    }

    private async Task LoadThumbnailAsync(Uri uri, int version)
    {
        // Not inside the binding's read of ThumbnailSource.
        await Task.Yield();
        ImageSource? source;
        try
        {
            source = ConcealUnwatchedImage && !IsWatched
                ? await EpisodeThumbnailLoader.LoadBlurredAsync(uri)
                : await loadThumbnail(uri);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (version != thumbnailVersion)
            return;
        thumbnailSource = source;
        PropertyChanged?.Invoke(
            this,
            new PropertyChangedEventArgs(nameof(ThumbnailSource)));
    }
}

public sealed class StremioCalendarDay(
    int day,
    bool isCurrentMonth,
    bool isToday,
    IReadOnlyList<StremioMediaCard> releases,
    string automationName)
{
    public int Day { get; } = day;

    public string DayText => Day.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public bool IsCurrentMonth { get; } = isCurrentMonth;

    public bool IsToday { get; } = isToday;

    public Visibility CurrentMonthVisibility => IsCurrentMonth
        ? Visibility.Visible
        : Visibility.Collapsed;

    public Brush DayBackground => new SolidColorBrush(
        IsToday
            ? Windows.UI.Color.FromArgb(255, 123, 91, 245)
            : Windows.UI.Colors.Transparent);

    public IReadOnlyList<StremioMediaCard> Releases { get; } = releases;

    /// <summary>The cell's Narrator name: its date and releases (Core StremioCalendarCell).</summary>
    public string AutomationName { get; } = automationName;
}

public sealed class StremioCalendarReleaseCard(
    DateTime releaseDate,
    StremioMediaCard card,
    string automationName)
{
    public DateTime ReleaseDate { get; } = releaseDate;

    public StremioMediaCard Card { get; } = card;

    /// <summary>The list item's Narrator name: its date and release (Core StremioCalendarCell).</summary>
    public string AutomationName { get; } = automationName;

    public string DayText => ReleaseDate.Day.ToString(
        System.Globalization.CultureInfo.InvariantCulture);

    public string WeekdayText => ReleaseDate.ToString(
        "ddd",
        System.Globalization.CultureInfo.CurrentCulture);

    public string ReleaseLabel => Card.ResumeVideoId.Length == 0
        ? Card.Metadata.Description
        : Card.ResumeVideoId;
}

/// <summary>
/// Resource lookups for view models, which bind outside MainPage's own
/// <c>Localized</c> helper. Falls back to the English text when a key is missing.
/// </summary>
internal static class ShellText
{
    public static string Get(string key, string fallback)
    {
        try
        {
            string value = ResourceLoader.GetForViewIndependentUse().GetString(key);
            return string.IsNullOrWhiteSpace(value) ? fallback : value;
        }
        catch (Exception)
        {
            return fallback;
        }
    }

    public static string Format(string key, string fallback, params object[] arguments) =>
        string.Format(CultureInfo.CurrentCulture, Get(key, fallback), arguments);

    /// <summary>
    /// An addon or catalog type the way official Stremio names it
    /// (<see cref="StremioTypeLabel"/>): the official TYPE_ translation, or
    /// the type itself with its first letter upper-cased.
    /// </summary>
    public static string ContentType(string type) => StremioTypeLabel.Translation(type) switch
    {
        StremioTypeTranslation.Movie => Get("ContentTypeMovie", "Movie"),
        StremioTypeTranslation.Series => Get("ContentTypeSeries", "Series"),
        StremioTypeTranslation.Channel => Get("ContentTypeChannel", "Channel"),
        StremioTypeTranslation.Tv => Get("ContentTypeTv", "TV channel"),
        StremioTypeTranslation.Other => Get("ContentTypeOther", "Other"),
        _ => StremioTypeLabel.Untranslated(type),
    };
}
