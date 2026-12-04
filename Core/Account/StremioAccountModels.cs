using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Addons;

namespace Stremio.Account;

public sealed record StremioLinkCode(
    string Code,
    Uri Link,
    Uri QrCode);

public sealed record StremioTraktInfo(
    DateTimeOffset CreatedAt,
    TimeSpan ExpiresIn)
{
    public bool IsActive(DateTimeOffset now) => now < CreatedAt + ExpiresIn;
}

public sealed record StremioAccountUser(
    string Id,
    string Email,
    string DisplayName,
    Uri? AvatarUri,
    StremioTraktInfo? Trakt)
{
    public bool HasActiveTrakt => Trakt?.IsActive(DateTimeOffset.UtcNow) == true;
}

public sealed record StremioAccountSession(
    string AuthKey,
    StremioAccountUser User);

public sealed record StremioAddonCollection(
    IReadOnlyList<AddonDescriptor> Addons,
    DateTimeOffset? LastModified);

public sealed record StremioLibraryItemState(
    DateTimeOffset? LastWatched,
    long TimeWatched,
    long TimeOffset,
    long OverallTimeWatched,
    int TimesWatched,
    int FlaggedWatched,
    long Duration,
    string VideoId,
    string Watched,
    bool NoNotifications)
{
    public static StremioLibraryItemState Empty { get; } = new(
        null,
        0,
        0,
        0,
        0,
        0,
        0,
        "",
        "",
        false);

    public double Progress => TimeOffset > 0 && Duration > 0
        ? Math.Clamp(TimeOffset * 100d / Duration, 0, 100)
        : TimesWatched > 0 || FlaggedWatched > 0 ? 100 : 0;
}

public sealed record StremioLibraryItem(
    string Id,
    string Name,
    string Type,
    Uri? PosterUri,
    string PosterShape,
    bool Removed,
    bool Temporary,
    DateTimeOffset? CreatedAt,
    DateTimeOffset ModifiedAt,
    StremioLibraryItemState State,
    string BehaviorHintsJson);

public sealed record StremioLibrarySyncResult(
    IReadOnlyList<StremioLibraryItem> Merged,
    IReadOnlyList<StremioLibraryItem> Push);

public static class StremioLibrarySyncPlanner
{
    public static StremioLibrarySyncResult Merge(
        IReadOnlyList<StremioLibraryItem> local,
        IReadOnlyList<StremioLibraryItem> remote)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(remote);
        var localById = ToLatestMap(local);
        var remoteById = ToLatestMap(remote);
        var merged = new List<StremioLibraryItem>();
        var push = new List<StremioLibraryItem>();
        foreach (string id in localById.Keys
                     .Concat(remoteById.Keys)
                     .Distinct(StringComparer.Ordinal)
                     .OrderBy(value => value, StringComparer.Ordinal))
        {
            bool hasLocal = localById.TryGetValue(id, out StremioLibraryItem? localItem);
            bool hasRemote = remoteById.TryGetValue(id, out StremioLibraryItem? remoteItem);
            if (!hasLocal)
            {
                merged.Add(remoteItem!);
                continue;
            }
            if (!hasRemote)
            {
                merged.Add(localItem!);
                push.Add(localItem!);
                continue;
            }

            if (remoteItem!.ModifiedAt > localItem!.ModifiedAt ||
                (remoteItem.ModifiedAt == localItem.ModifiedAt &&
                 FillsStatelessTombstone(localItem, remoteItem)))
            {
                merged.Add(remoteItem);
            }
            else
            {
                merged.Add(localItem);
                if (localItem.ModifiedAt > remoteItem.ModifiedAt)
                    push.Add(localItem);
            }
        }

        return new StremioLibrarySyncResult(merged, push);
    }

    // A tombstone line saved before tombstones kept the watch state restores
    // without one (StremioLocalLibraryCodec). The account's removed record of
    // the same change has that state; keeping the local copy on the tie would
    // let a later add or details change push the empty state over it.
    private static bool FillsStatelessTombstone(
        StremioLibraryItem local,
        StremioLibraryItem remote) =>
        local.Removed && !local.Temporary &&
        remote.Removed && !remote.Temporary &&
        local.State == StremioLibraryItemState.Empty &&
        remote.State != StremioLibraryItemState.Empty;

    private static Dictionary<string, StremioLibraryItem> ToLatestMap(
        IReadOnlyList<StremioLibraryItem> items)
    {
        var map = new Dictionary<string, StremioLibraryItem>(StringComparer.Ordinal);
        foreach (StremioLibraryItem item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Id))
                continue;
            if (!map.TryGetValue(item.Id, out StremioLibraryItem? existing) ||
                item.ModifiedAt > existing.ModifiedAt)
            {
                map[item.Id] = item;
            }
        }
        return map;
    }
}

public interface IStremioAccountApiClient
{
    Task<StremioAccountSession> LoginAsync(
        string email,
        string password,
        CancellationToken cancellationToken);

    Task<StremioAccountSession> RegisterAsync(
        string email,
        string password,
        bool marketingConsent,
        CancellationToken cancellationToken);

    Task LogoutAsync(
        string authKey,
        CancellationToken cancellationToken);

    Task<StremioLinkCode> CreateLinkCodeAsync(CancellationToken cancellationToken);

    Task<string?> TryReadLinkAuthKeyAsync(
        string code,
        CancellationToken cancellationToken);

    Task<StremioAccountUser> GetUserAsync(
        string authKey,
        CancellationToken cancellationToken);

    Task LogoutTraktAsync(
        string authKey,
        CancellationToken cancellationToken);

    Task<Uri> ExportDataAsync(
        string authKey,
        CancellationToken cancellationToken);

    Task<StremioAddonCollection> GetAddonCollectionAsync(
        string authKey,
        CancellationToken cancellationToken);

    Task SetAddonCollectionAsync(
        string authKey,
        IReadOnlyList<AddonDescriptor> addons,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<StremioLibraryItem>> GetLibraryAsync(
        string authKey,
        CancellationToken cancellationToken);

    Task PutLibraryAsync(
        string authKey,
        IReadOnlyList<StremioLibraryItem> changes,
        CancellationToken cancellationToken);
}

public sealed class StremioApiException(string message, long? code = null)
    : Exception(message)
{
    public long? Code { get; } = code;
}
