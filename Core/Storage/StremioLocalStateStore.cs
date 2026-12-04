using System;
using System.Collections.Generic;
using System.Linq;
using Stremio.Account;
using Stremio.Addons;
using Stremio.Diagnostics;
using Stremio.Library;
using Stremio.Playback;
using Stremio.Search;
using Stremio.Settings;

namespace Stremio.Storage;

/// <summary>
/// The shell's local state: installed addons, search history, settings,
/// Library, Continue Watching, Library tombstones and the last played
/// streams. Existing file names and keys are retained; legacy addon lists
/// migrate to complete, ordered collections. Removing an account's data from
/// the device is marked before it starts, so a start after an exit or a
/// failure halfway finishes it before anything reads that data.
/// </summary>
internal sealed class StremioLocalStateStore
{
    // Every stream played on this device, like core's unlimited
    // StreamsBucket; no settings value ever held it, the key only satisfies
    // the file store.
    private const string StreamsSettingsKey = "stremio.streams.v1";
    private const string StreamsFileName = "streams.v1.txt";
    private const string LibrarySettingsKey = "stremio.library.v1";
    private const string LibraryTombstonesSettingsKey = "stremio.library-tombstones.v1";
    private const string ContinueWatchingSettingsKey = "stremio.continue-watching.v1";
    private const string LibraryFileName = "library.v1.txt";
    private const string LibraryTombstonesFileName = "library-tombstones.v1.txt";
    private const string ContinueWatchingFileName = "continue-watching.v1.txt";
    private const string AddonSettingsKey = "stremio.addons.v1";
    private const string SearchHistorySettingsKey = "stremio.search-history.v1";
    // LocalSettings values are capped at 8 KB; many configured addon URLs or
    // a long search history exceed it, and that write throws.
    private const string AddonsFileName = "addons.v1.txt";
    private const string CompleteAddonCollectionHeader = "# full-addon-collection\n";
    private const string SearchHistoryFileName = "search-history.v1.txt";
    // Set once the Library and Continue Watching saved by builds that read
    // a title as watched from its progress have their watch counts
    // (StremioWatchedState.CountLegacyWatched).
    private const string LegacyWatchedCountedSettingsKey = "stremio.legacy-watched-counted.v1";
    // Set from the start of an account's removal from this device until its
    // data is cleared (StremioAccountService.ClearAccountSession).
    private const string AccountRemovalSettingsKey = "stremio.account-removal-pending.v1";
    private const int MaximumStoredContinueWatchingItems = 40;
    private readonly IStremioLocalStateStorage storage;
    private readonly RuntimeDiagnosticSink appendDiagnosticAsync;

    public StremioLocalStateStore(
        IStremioLocalStateStorage storage,
        RuntimeDiagnosticSink appendDiagnosticAsync)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(appendDiagnosticAsync);
        this.storage = storage;
        this.appendDiagnosticAsync = appendDiagnosticAsync;
    }

    /// <summary>
    /// The saved addon manifest URLs, or null when no addon list was saved.
    /// </summary>
    public Uri[]? RestoreInstalledAddonUrls()
    {
        if (storage.TryRead(AddonsFileName, AddonSettingsKey) is not string stored ||
            string.IsNullOrWhiteSpace(stored))
        {
            return null;
        }

        bool complete = stored.StartsWith(
            CompleteAddonCollectionHeader,
            StringComparison.Ordinal);
        IEnumerable<Uri> urls = stored
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => Uri.TryCreate(
                Uri.UnescapeDataString(line),
                UriKind.Absolute,
                out Uri? manifestUri) ? manifestUri : null)
            .OfType<Uri>();
        // Older files contain only non-default addons. New snapshots include
        // every position and can represent a deliberately empty collection.
        return complete ? urls.ToArray() : [.. OfficialAddonCatalog.DefaultTransportUrls, .. urls];
    }

    public void PersistInstalledAddons(IEnumerable<Uri> transportUrls)
    {
        if (!storage.TryWrite(AddonsFileName, SerializeAddons(transportUrls), AddonSettingsKey))
        {
            _ = appendDiagnosticAsync(
                "Installed addon persistence failed",
                exception: null);
        }
    }

    private static string SerializeAddons(IEnumerable<Uri> transportUrls) =>
        CompleteAddonCollectionHeader + string.Join(
            "\n",
            transportUrls.Select(url => Uri.EscapeDataString(url.AbsoluteUri)));

    public StremioSearchHistory RestoreSearchHistory()
    {
        return StremioSearchHistory.Parse(
            storage.TryRead(SearchHistoryFileName, SearchHistorySettingsKey));
    }

    public void PersistSearchHistory(StremioSearchHistory searchHistory)
    {
        if (!storage.TryWrite(
                SearchHistoryFileName,
                searchHistory.Serialize(),
                SearchHistorySettingsKey))
        {
            _ = appendDiagnosticAsync(
                "Search history persistence failed",
                exception: null);
        }
    }

    public StremioStreamsBucket RestoreStreams()
    {
        return StremioStreamsBucket.Parse(
            storage.TryRead(StreamsFileName, StreamsSettingsKey));
    }

    public void PersistStreams(StremioStreamsBucket streams)
    {
        if (!storage.TryWrite(
                StreamsFileName,
                streams.Serialize(),
                StreamsSettingsKey))
        {
            _ = appendDiagnosticAsync(
                "Stream history persistence failed",
                exception: null);
        }
    }

    public StremioUserSettings RestoreUserSettings()
    {
        string? stored = storage.ReadSetting(
            StremioUserSettings.StorageKey);
        return StremioSettingsCodec.Deserialize(stored);
    }

    public void PersistUserSettings(StremioUserSettings userSettings)
    {
        storage.WriteSetting(
            StremioUserSettings.StorageKey,
            StremioSettingsCodec.Serialize(userSettings));
    }

    public void PersistContinueWatching(IEnumerable<StremioLocalMediaRecord> continueWatchingItems)
    {
        if (!storage.TryWrite(
                ContinueWatchingFileName,
                string.Join(
                    "\n",
                    continueWatchingItems
                        .Take(MaximumStoredContinueWatchingItems)
                        .Select(StremioLocalLibraryCodec.SerializeMedia)),
                ContinueWatchingSettingsKey))
        {
            _ = appendDiagnosticAsync(
                "Continue Watching persistence failed",
                exception: null);
        }
    }

    /// <summary>
    /// Passes each saved Continue Watching record to <paramref name="restore"/>.
    /// A line that fails to parse, or whose restore throws, is skipped.
    /// </summary>
    public void RestoreContinueWatching(Action<StremioLocalMediaRecord> restore)
    {
        RestoreMediaLines(
            storage.TryRead(ContinueWatchingFileName, ContinueWatchingSettingsKey),
            restore);
    }

    public void PersistLibrary(IEnumerable<StremioLocalMediaRecord> libraryItems)
    {
        if (!storage.TryWrite(
                LibraryFileName,
                string.Join("\n", libraryItems.Select(StremioLocalLibraryCodec.SerializeMedia)),
                LibrarySettingsKey))
        {
            _ = appendDiagnosticAsync(
                "Library persistence failed",
                exception: null);
        }
    }

    /// <summary>
    /// Passes each saved Library record to <paramref name="restore"/>. A line
    /// that fails to parse, or whose restore throws, is skipped.
    /// </summary>
    public void RestoreLibrary(Action<StremioLocalMediaRecord> restore)
    {
        RestoreMediaLines(
            storage.TryRead(LibraryFileName, LibrarySettingsKey),
            restore);
    }

    /// <summary>
    /// Whether the restored Library and Continue Watching still need the
    /// watch counts of the titles older builds saved as watched: true until
    /// <see cref="MarkLegacyWatchedCounted"/> ran once on this install.
    /// </summary>
    public bool NeedsLegacyWatchedCount() =>
        storage.ReadSetting(LegacyWatchedCountedSettingsKey) is null;

    public void MarkLegacyWatchedCounted()
    {
        storage.WriteSetting(LegacyWatchedCountedSettingsKey, "1");
    }

    /// <summary>
    /// Whether an account's removal began and has not finished: its data
    /// must be cleared before any of it is read. Throws
    /// <see cref="StremioAccountDataRemovalException"/> when that cannot be
    /// read, so the data stays unread then too.
    /// </summary>
    public bool IsAccountRemovalPending()
    {
        try
        {
            return storage.ReadSetting(AccountRemovalSettingsKey) is not null;
        }
        catch (Exception exception)
        {
            throw new StremioAccountDataRemovalException(exception);
        }
    }

    /// <summary>
    /// Marks an account's removal as begun, before anything of it changes.
    /// Throws <see cref="StremioAccountDataRemovalException"/> when the mark
    /// cannot be saved.
    /// </summary>
    public void BeginAccountRemoval()
    {
        try
        {
            storage.WriteSetting(AccountRemovalSettingsKey, "1");
        }
        catch (Exception exception)
        {
            throw new StremioAccountDataRemovalException(exception);
        }
    }

    /// <summary>
    /// Clears every saved copy of the account data: the search history, the
    /// Library, its tombstones, Continue Watching, the last played streams,
    /// and the installed addons back to the default set, each with the
    /// legacy settings value it replaced. The user settings and the device's
    /// own markers stay. Throws <see cref="StremioAccountDataRemovalException"/>
    /// at the first that fails.
    /// </summary>
    public void ClearAccountData()
    {
        try
        {
            storage.Write(SearchHistoryFileName, "", SearchHistorySettingsKey);
            storage.Write(LibraryFileName, "", LibrarySettingsKey);
            storage.Write(LibraryTombstonesFileName, "", LibraryTombstonesSettingsKey);
            storage.Write(ContinueWatchingFileName, "", ContinueWatchingSettingsKey);
            storage.Write(StreamsFileName, "", StreamsSettingsKey);
            // Configured addon URLs can carry debrid or Trakt credentials.
            storage.Write(
                AddonsFileName,
                SerializeAddons(OfficialAddonCatalog.DefaultTransportUrls),
                AddonSettingsKey);
        }
        catch (Exception exception)
        {
            throw new StremioAccountDataRemovalException(exception);
        }
    }

    /// <summary>
    /// Marks the removal as finished once <see cref="ClearAccountData"/>
    /// succeeded. Throws <see cref="StremioAccountDataRemovalException"/> when
    /// the mark cannot be removed; the next start then clears the data again.
    /// </summary>
    public void EndAccountRemoval()
    {
        try
        {
            storage.RemoveSetting(AccountRemovalSettingsKey);
        }
        catch (Exception exception)
        {
            throw new StremioAccountDataRemovalException(exception);
        }
    }

    public void PersistLibraryTombstones(IEnumerable<StremioLibraryItem> libraryTombstones)
    {
        string stored = string.Join(
            "\n",
            libraryTombstones.Select(StremioLocalLibraryCodec.SerializeTombstone));
        if (!storage.TryWrite(
                LibraryTombstonesFileName,
                stored,
                LibraryTombstonesSettingsKey))
        {
            _ = appendDiagnosticAsync(
                "Library tombstone persistence failed",
                exception: null);
        }
    }

    /// <summary>
    /// Passes each saved Library tombstone to <paramref name="restore"/>. A
    /// line that fails to parse, or whose restore throws, is skipped.
    /// </summary>
    public void RestoreLibraryTombstones(Action<StremioLibraryItem> restore)
    {
        if (storage.TryRead(
                LibraryTombstonesFileName,
                LibraryTombstonesSettingsKey) is not string stored)
        {
            return;
        }
        foreach (string line in stored.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                if (StremioLocalLibraryCodec.ParseTombstone(line, DateTimeOffset.UtcNow) is { } item)
                    restore(item);
            }
            catch (Exception exception)
            {
                System.Diagnostics.Debug.WriteLine(exception);
            }
        }
    }

    private static void RestoreMediaLines(
        string? stored,
        Action<StremioLocalMediaRecord> restore)
    {
        if (stored is null)
            return;
        foreach (string line in stored.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                if (StremioLocalLibraryCodec.ParseMedia(line, DateTimeOffset.UtcNow) is { } record)
                    restore(record);
            }
            catch (Exception exception)
            {
                System.Diagnostics.Debug.WriteLine(exception);
            }
        }
    }
}

/// <summary>
/// What this device holds of an account may still be saved: clearing it
/// failed, or whether it must be cleared could not be read. That data stays
/// unread and the removal is offered again; this is never a sign-out.
/// </summary>
internal sealed class StremioAccountDataRemovalException(Exception innerException)
    : Exception("The account data on this device could not be cleared.", innerException);
