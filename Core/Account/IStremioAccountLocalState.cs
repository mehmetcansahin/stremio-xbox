using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Account;

/// <summary>
/// The shell's side of an account change: the local Library, Continue
/// Watching, tombstones and search history it owns, and the views built
/// from them and from the installed addons. <see cref="StremioAccountService"/>
/// decides when they change; the shell changes them on the UI thread.
/// </summary>
internal interface IStremioAccountLocalState
{
    /// <summary>
    /// The local Library, Continue Watching and tombstones as account
    /// library items, read when a sync needs them.
    /// </summary>
    IReadOnlyList<StremioLibraryItem> BuildLocalAccountLibrary();

    /// <summary>
    /// Replaces the local Library, Continue Watching and tombstones with a
    /// merged account library, saves them and refreshes their views.
    /// </summary>
    void ApplyAccountLibrary(IReadOnlyList<StremioLibraryItem> items);

    /// <summary>
    /// Empties the search history, the Library, Continue Watching,
    /// tombstones and last played streams in view, and clears the
    /// notification counts. The account service clears their saved copies
    /// afterwards (StremioLocalStateStore.ClearAccountData).
    /// </summary>
    void ClearLocalAccountData();

    /// <summary>
    /// Refreshes the views after a reset to the default addon set: addon
    /// cards, Home rows, Library, Calendar and Continue Watching.
    /// </summary>
    void RefreshAfterLocalAccountReset();

    /// <summary>The installed addon list changed.</summary>
    void RefreshInstalledAddonCards();

    /// <summary>
    /// Pushes the installed addons to the account; a failure only changes
    /// the shown status.
    /// </summary>
    Task TryPushAddonCollectionAsync(CancellationToken cancellationToken);

    Task LoadLibraryNotificationsAsync(CancellationToken cancellationToken);
}
