using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Lifecycle;

namespace Stremio.Addons;

/// <summary>What a row's Install/Uninstall button does when pressed.</summary>
internal enum StremioAddonRowAction
{
    /// <summary>
    /// A protected installed addon: its button is disabled, so nothing
    /// happens.
    /// </summary>
    None,

    /// <summary>An installed addon is uninstalled after the user confirms.</summary>
    Uninstall,

    /// <summary>
    /// A community addon that needs configuring before it can be installed
    /// opens its configuration page instead.
    /// </summary>
    Configure,

    /// <summary>A community addon is installed.</summary>
    Install,
}

/// <summary>
/// The Addons page's list: whether it shows the installed addons or the
/// community catalog, the media-type filter, the community catalog itself and
/// its request scope. The page keeps the controls, the status line, focus and
/// localized text.
/// </summary>
/// <remarks>
/// The page calls it on the UI thread. Awaits keep the caller's context, so
/// <see cref="LoadCommunityAsync"/> returns on the UI thread.
/// </remarks>
internal sealed class StremioAddonsView
{
    /// <summary>The type filter that shows every addon.</summary>
    public const string AllTypes = "all";

    private readonly LatestRequestCancellation communityRequests = new();
    private readonly List<AddonDescriptor> community = [];

    /// <summary>The community catalog shows; false: the installed addons.</summary>
    public bool ShowingCommunity { get; private set; }

    /// <summary>The selected media type, or <see cref="AllTypes"/>.</summary>
    public string TypeFilter { get; private set; } = AllTypes;

    /// <summary>The community catalog as last loaded; empty until it loads.</summary>
    public IReadOnlyList<AddonDescriptor> Community => community;

    /// <summary>
    /// Shows the installed addons or the community catalog, with every type.
    /// Choosing Installed cancels a community load in flight. Returns true
    /// when the community catalog shows and has not loaded yet: the page
    /// loads it now, otherwise it only redraws the rows.
    /// </summary>
    public bool SelectCatalog(bool showCommunity)
    {
        ShowingCommunity = showCommunity;
        TypeFilter = AllTypes;
        if (!showCommunity)
        {
            CancelCommunityLoad();
            return false;
        }

        return community.Count == 0;
    }

    /// <summary>Filters the rows by a media type (or <see cref="AllTypes"/>).</summary>
    public void SelectType(string type) => TypeFilter = type;

    /// <summary>Whether the type menu checks <paramref name="type"/>.</summary>
    public bool IsTypeSelected(string type) =>
        string.Equals(TypeFilter, type, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The type menu: <see cref="AllTypes"/>, then the types of the addons
    /// that show (installed or community).
    /// </summary>
    public IReadOnlyList<string> TypeMenu(IEnumerable<AddonDescriptor> installed)
    {
        ArgumentNullException.ThrowIfNull(installed);
        IEnumerable<AddonDescriptor> source = ShowingCommunity ? community : installed;
        return [AllTypes, .. AddonCatalogFilter.DistinctTypes(source)];
    }

    /// <summary>
    /// The rows that show for the search text: the installed addons, or the
    /// community catalog marked installed where <paramref name="isInstalled"/>
    /// says so, both in their own order.
    /// </summary>
    public IEnumerable<(AddonDescriptor Addon, bool IsInstalled)> Rows(
        IEnumerable<AddonDescriptor> installed,
        string searchText,
        Func<Uri, bool> isInstalled)
    {
        ArgumentNullException.ThrowIfNull(installed);
        ArgumentNullException.ThrowIfNull(isInstalled);
        string query = searchText.Trim();
        if (!ShowingCommunity)
        {
            return AddonCatalogFilter.Filter(installed, TypeFilter, query)
                .Select(addon => (addon, true));
        }

        return AddonCatalogFilter.Filter(community, TypeFilter, query)
            .Select(addon => (addon, isInstalled(addon.TransportUrl)));
    }

    /// <summary>
    /// Starts a community catalog load linked to the shell: cancels the one
    /// before it.
    /// </summary>
    public LatestRequest BeginCommunityLoad(CancellationToken shellToken) =>
        communityRequests.Begin(shellToken);

    /// <summary>
    /// False once a newer load began, the load was cancelled, or the page
    /// went back to the installed addons.
    /// </summary>
    public bool IsCurrent(LatestRequest request) =>
        ShowingCommunity && communityRequests.IsCurrent(request);

    /// <summary>
    /// Loads the community catalog. Returns true when the catalog was
    /// replaced, false, dropping it, when the load is no longer current.
    /// A failure, cancellation included, is thrown.
    /// </summary>
    public async Task<bool> LoadCommunityAsync(
        LatestRequest request,
        Func<CancellationToken, Task<IReadOnlyList<AddonDescriptor>>> load)
    {
        ArgumentNullException.ThrowIfNull(load);
        IReadOnlyList<AddonDescriptor> loaded = await load(request.CancellationToken);
        if (!IsCurrent(request))
            return false;

        community.Clear();
        community.AddRange(loaded);
        return true;
    }

    /// <summary>Cancels the community load in flight, if any.</summary>
    public void CancelCommunityLoad() => communityRequests.Dispose();

    /// <summary>What pressing a row's Install/Uninstall button does.</summary>
    public static StremioAddonRowAction ActionFor(AddonDescriptor addon, bool isInstalled)
    {
        ArgumentNullException.ThrowIfNull(addon);
        if (isInstalled)
        {
            return addon.IsProtected
                ? StremioAddonRowAction.None
                : StremioAddonRowAction.Uninstall;
        }

        return addon.Manifest.IsConfigurationRequired
            ? StremioAddonRowAction.Configure
            : StremioAddonRowAction.Install;
    }

    /// <summary>
    /// The body of the dialog a stremio:// addon link opens: the manifest
    /// address first, then the addon's description, if it has one, on one
    /// line of at most 300 characters. The description is the addon's own
    /// text, so it must not push the real address out of view or imitate
    /// another one above it.
    /// </summary>
    public static string InstallConfirmationText(AddonManifest manifest, Uri manifestUri)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(manifestUri);
        string description = string.Join(
            ' ',
            manifest.Description.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (description.Length > 300)
            description = description[..300] + "…";
        return description.Length == 0
            ? manifestUri.AbsoluteUri
            : $"{manifestUri.AbsoluteUri}\n\n{description}";
    }
}
