using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Account;
using Stremio.Diagnostics;
using Stremio.Storage;

namespace Stremio.Addons;

/// <summary>
/// The installed addon list: restore and save, the official manifest
/// refresh, installs and removals, the Community catalog and the account
/// addon collection push. Every change to the list is saved before the
/// method returns; pushes reach the account one after another, in call
/// order. The shell keeps the view: cards, dialogs, focus and status text.
/// </summary>
/// <remarks>
/// Awaits keep the caller's context (no ConfigureAwait(false)): the shell
/// reads and changes the list on the UI thread, and so does this class
/// after a manifest request completes.
/// </remarks>
internal sealed class StremioAddonService
{
    private readonly IAddonProtocolClient addonProtocolClient;
    private readonly IStremioAccountApiClient accountApiClient;
    private readonly StremioLocalStateStore localStateStore;
    private readonly RuntimeDiagnosticSink appendDiagnosticAsync;

    // False on the console: nothing there serves 127.0.0.1 to the app, so a
    // loopback manifest (Local Files, http://127.0.0.1:11470/local-addon)
    // only fails after two ~2 s connect attempts (WinHTTP 12029), and the
    // whole startup waits for them.
    private readonly bool loopbackAddonsReachable;

    // Saved addons whose manifests have not loaded still occupy their URL's
    // place. Account synchronization replaces these slots with its snapshot.
    private readonly List<InstalledAddonSlot> installedSlots =
        OfficialAddonCatalog.CreateFallbackDescriptors()
            .Select(InstalledAddonSlot.Loaded)
            .ToList();

    // The last push started; the next one waits for it.
    private Task addonCollectionPush = Task.CompletedTask;

    // Changed by ResetToDefaultAddons: a push queued before a sign-out
    // must not send the old account's list, and an install or removal the
    // user chose for that account must not reach the next one.
    private int accountResetGeneration;

    public StremioAddonService(
        IAddonProtocolClient addonProtocolClient,
        IStremioAccountApiClient accountApiClient,
        StremioLocalStateStore localStateStore,
        RuntimeDiagnosticSink appendDiagnosticAsync,
        bool loopbackAddonsReachable)
    {
        ArgumentNullException.ThrowIfNull(addonProtocolClient);
        ArgumentNullException.ThrowIfNull(accountApiClient);
        ArgumentNullException.ThrowIfNull(localStateStore);
        ArgumentNullException.ThrowIfNull(appendDiagnosticAsync);
        this.addonProtocolClient = addonProtocolClient;
        this.accountApiClient = accountApiClient;
        this.localStateStore = localStateStore;
        this.appendDiagnosticAsync = appendDiagnosticAsync;
        this.loopbackAddonsReachable = loopbackAddonsReachable;
    }

    /// <summary>
    /// A copy of the installed addons in order, without the saved addons
    /// whose manifests have not loaded. <see cref="PushAddonCollectionAsync"/>
    /// keeps those on the account.
    /// </summary>
    public IReadOnlyList<AddonDescriptor> InstalledAddons =>
        installedSlots
            .Select(slot => slot.Descriptor)
            .OfType<AddonDescriptor>()
            .ToArray();

    public bool IsInstalled(Uri transportUrl) =>
        installedSlots.Any(slot =>
            slot.TransportUrl == transportUrl && slot.Descriptor is not null);

    /// <summary>
    /// Reads an address typed into "+ Add addon". When it is not a manifest
    /// address, <paramref name="httpsRequired"/> says whether only its
    /// plain-http scheme is wrong (loopback http stays allowed).
    /// </summary>
    public static bool TryNormalizeManifestUrl(
        string text,
        [NotNullWhen(true)] out Uri? manifestUri,
        out bool httpsRequired)
    {
        try
        {
            manifestUri = AddonRequestBuilder.NormalizeManifestUri(text);
            httpsRequired = false;
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            manifestUri = null;
            httpsRequired = AddonRequestBuilder.IsInsecureRemoteManifestUrl(text);
            return false;
        }
    }

    /// <summary>
    /// Reloads the manifests of the official addons. A failed one keeps its
    /// previous manifest; <paramref name="recordFailure"/> sees each failure
    /// before its diagnostic is written.
    /// </summary>
    public async Task RefreshOfficialAddonsAsync(
        Action<Exception> recordFailure,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(recordFailure);
        AddonDescriptor[] official = InstalledAddons
            .Where(addon => addon.IsOfficial)
            .ToArray();
        foreach (AddonDescriptor descriptor in official)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await RefreshOfficialAddonAsync(descriptor, recordFailure, cancellationToken);
        }
    }

    private async Task RefreshOfficialAddonAsync(
        AddonDescriptor descriptor,
        Action<Exception> recordFailure,
        CancellationToken cancellationToken)
    {
        try
        {
            AddonManifest manifest = await addonProtocolClient.GetManifestAsync(
                descriptor.TransportUrl,
                cancellationToken);
            int index = installedSlots.FindIndex(slot => slot.Descriptor == descriptor);
            if (index >= 0)
            {
                installedSlots[index] = InstalledAddonSlot.Loaded(descriptor with
                {
                    Manifest = manifest,
                });
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            recordFailure(exception);
            System.Diagnostics.Debug.WriteLine(exception);
            await appendDiagnosticAsync(
                $"Official manifest failed: {descriptor.TransportUrl}",
                exception);
        }
    }

    /// <summary>
    /// The Community catalog (stremio-core's addon_catalog/all/community),
    /// keeping the first entry for each manifest id.
    /// </summary>
    public async Task<IReadOnlyList<AddonDescriptor>> LoadCommunityAddonsAsync(
        CancellationToken cancellationToken)
    {
        IReadOnlyList<AddonDescriptor> community = await addonProtocolClient
            .GetAddonCatalogAsync(
                OfficialAddonCatalog.CinemetaTransportUrl,
                "all",
                "community",
                cancellationToken);
        var addons = new List<AddonDescriptor>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (AddonDescriptor descriptor in community)
        {
            if (seen.Add(descriptor.Manifest.Id))
                addons.Add(descriptor);
        }
        return addons;
    }

    /// <summary>
    /// Fetches a manifest to install. Fetch and parse failures surface as
    /// <see cref="AddonManifestFetchException"/>.
    /// </summary>
    public Task<AddonManifest> GetManifestAsync(
        Uri manifestUri,
        CancellationToken cancellationToken) =>
        AddonManifestFailurePolicy.GetManifestAsync(
            addonProtocolClient,
            manifestUri,
            cancellationToken);

    /// <summary>
    /// Installs a fetched manifest like <see cref="Install"/>. Throws
    /// <see cref="InvalidOperationException"/>, changing nothing, when an
    /// addon with its id is a built-in one from another address.
    /// </summary>
    public void InstallManifest(AddonManifest manifest, Uri manifestUri)
    {
        // A manifest from another server must not reuse a built-in addon's
        // identity, even though separate configured URLs can coexist.
        if (InstalledAddons.Any(addon =>
                (addon.IsOfficial || addon.IsProtected) &&
                addon.TransportUrl != manifestUri &&
                string.Equals(
                    addon.Manifest.Id,
                    manifest.Id,
                    StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                $"Addon '{manifest.Id}' would replace a built-in addon.");
        }

        Install(new AddonDescriptor(
            manifest,
            manifestUri,
            IsOfficial: false));
    }

    /// <summary>
    /// Fetches the manifest at <paramref name="manifestUri"/>, lets
    /// <paramref name="confirm"/> review it when given, then installs it like
    /// <see cref="InstallManifest"/>. The install belongs to the account the
    /// list belonged to when the call began: after a sign-out or sign-in
    /// while the fetch or the review awaited, it changes nothing and answers
    /// <see cref="AddonInstallOutcome.AccountChanged"/>, so the address,
    /// which can carry that account's debrid or Trakt credentials, never
    /// reaches the next account. Fetch failures are those of
    /// <see cref="GetManifestAsync"/>.
    /// </summary>
    public async Task<AddonInstallOutcome> InstallFromManifestUriAsync(
        Uri manifestUri,
        Func<AddonManifest, Task<bool>>? confirm,
        CancellationToken cancellationToken)
    {
        int generation = accountResetGeneration;
        AddonManifest manifest = await GetManifestAsync(manifestUri, cancellationToken);
        if (generation != accountResetGeneration)
            return AddonInstallOutcome.AccountChanged;
        if (confirm is not null && !await confirm(manifest))
            return AddonInstallOutcome.Declined;
        if (generation != accountResetGeneration)
            return AddonInstallOutcome.AccountChanged;
        InstallManifest(manifest, manifestUri);
        return AddonInstallOutcome.Installed;
    }

    /// <summary>
    /// Adds the addon at the end, replacing only an installation from the
    /// same address, including one whose manifest has not loaded.
    /// </summary>
    public void Install(AddonDescriptor descriptor)
    {
        installedSlots.RemoveAll(slot => slot.TransportUrl == descriptor.TransportUrl);
        installedSlots.Add(InstalledAddonSlot.Loaded(descriptor));
        PersistInstalledAddons();
    }

    public void Uninstall(Uri transportUrl)
    {
        installedSlots.RemoveAll(slot => slot.TransportUrl == transportUrl);
        PersistInstalledAddons();
    }

    /// <summary>
    /// Removes the addon at <paramref name="transportUrl"/> once
    /// <paramref name="confirm"/> agrees. False, changing nothing, when it
    /// does not, or when a sign-out or sign-in reset the list while it
    /// awaited: the removal was chosen for the account that left.
    /// </summary>
    public async Task<bool> UninstallAsync(Uri transportUrl, Func<Task<bool>> confirm)
    {
        ArgumentNullException.ThrowIfNull(confirm);
        int generation = accountResetGeneration;
        if (!await confirm() || generation != accountResetGeneration)
            return false;
        Uninstall(transportUrl);
        return true;
    }

    public void RemoveAddons(Predicate<AddonDescriptor> match)
    {
        installedSlots.RemoveAll(slot =>
            slot.Descriptor is AddonDescriptor addon && match(addon));
        PersistInstalledAddons();
    }

    /// <summary>
    /// Replaces the installed list with the account's exact collection,
    /// including its order, removals and separately configured URLs.
    /// </summary>
    public void ReplaceAddonCollection(IEnumerable<AddonDescriptor> addons)
    {
        installedSlots.Clear();
        foreach (AddonDescriptor remote in addons)
            installedSlots.Add(InstalledAddonSlot.Loaded(remote));
        PersistInstalledAddons();
    }

    /// <summary>
    /// Back to the default addon set, as after a sign-out. Saved addons that
    /// were never restored are dropped too.
    /// </summary>
    public void ResetToDefaultAddons()
    {
        accountResetGeneration++;
        // Keep manifests already refreshed from the network for the defaults.
        IReadOnlyList<AddonDescriptor> installed = InstalledAddons;
        AddonDescriptor[] defaultAddons = OfficialAddonCatalog.CreateFallbackDescriptors()
            .Select(fallback => installed.FirstOrDefault(addon =>
                    addon.TransportUrl == fallback.TransportUrl) is AddonDescriptor current
                ? fallback with { Manifest = current.Manifest }
                : fallback)
            .ToArray();
        installedSlots.Clear();
        installedSlots.AddRange(defaultAddons.Select(InstalledAddonSlot.Loaded));
        PersistInstalledAddons();
    }

    /// <summary>
    /// Restores the complete saved collection in order. Unreachable manifests
    /// keep their slots for later saves. Built-in fallbacks occupy only their
    /// saved positions; loopback manifests are skipped on the console.
    /// False when no list was saved or the restore was cancelled.
    /// </summary>
    public async Task<bool> RestoreInstalledAddonsAsync(CancellationToken cancellationToken)
    {
        if (localStateStore.RestoreInstalledAddonUrls() is not Uri[] manifestUris)
            return false;

        IReadOnlyList<AddonDescriptor> defaults = OfficialAddonCatalog.CreateFallbackDescriptors();
        installedSlots.Clear();
        // Set every slot before awaiting: an install or account sync can
        // change the list while a manifest request is in flight.
        foreach (Uri manifestUri in manifestUris)
        {
            AddonDescriptor? fallback = defaults.FirstOrDefault(addon =>
                addon.TransportUrl == manifestUri);
            installedSlots.Add(fallback is null
                ? InstalledAddonSlot.NotLoaded(manifestUri)
                : InstalledAddonSlot.Loaded(fallback));
        }
        foreach (Uri manifestUri in manifestUris)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (OfficialAddonCatalog.DefaultTransportUrls.Contains(manifestUri))
                    continue;
                if (!loopbackAddonsReachable && manifestUri.IsLoopback)
                    continue;
                AddonManifest manifest = await addonProtocolClient.GetManifestAsync(
                    manifestUri,
                    cancellationToken);
                // An install or account sync may have taken the place meanwhile.
                int index = installedSlots.FindIndex(slot => slot.IsEmptyFor(manifestUri));
                if (index < 0)
                    continue;
                installedSlots[index] = InstalledAddonSlot.Loaded(
                    new AddonDescriptor(manifest, manifestUri, IsOfficial: false));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception exception)
            {
                // Offline, a sleeping free-tier host that outlives the request
                // timeout, or Local Files without a desktop streaming server on
                // 127.0.0.1:11470. It keeps its place for the next start.
                System.Diagnostics.Debug.WriteLine(exception);
            }
        }
        return true;
    }

    private void PersistInstalledAddons()
    {
        // Persist the whole order, including defaults and unloaded slots.
        IEnumerable<Uri> transportUrls = installedSlots.Select(slot => slot.TransportUrl);
        localStateStore.PersistInstalledAddons(transportUrls);
    }

    /// <summary>
    /// Sends the whole installed list, built-in addons included, as the
    /// account's addon collection. Pushes reach the account in call order;
    /// a saved addon whose manifest has not loaded is sent with the
    /// account's manifest for it.
    /// </summary>
    public Task PushAddonCollectionAsync(
        string authKey,
        CancellationToken cancellationToken)
    {
        Task push = PushAfterAsync(addonCollectionPush, authKey, accountResetGeneration, cancellationToken);
        addonCollectionPush = push;
        return push;
    }

    // Pushes reach the account in call order. One that waited sends the list
    // as it is at its turn; one whose account was reset meanwhile sends nothing.
    private async Task PushAfterAsync(
        Task previous,
        string authKey,
        int generation,
        CancellationToken cancellationToken)
    {
        try
        {
            await previous;
        }
        catch (Exception)
        {
            // Its own caller saw it.
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (generation != accountResetGeneration)
            return;
        IReadOnlyList<AddonDescriptor> addons = InstalledAddons;
        if (installedSlots.Any(slot => slot.Descriptor is null))
        {
            // A saved addon whose manifest has not loaded is still installed: the
            // account keeps its manifest, so send that instead of removing it.
            StremioAddonCollection account = await accountApiClient.GetAddonCollectionAsync(
                authKey,
                cancellationToken);
            if (generation != accountResetGeneration)
                return;
            addons = installedSlots
                .Select(slot => slot.Descriptor ??
                    account.Addons.FirstOrDefault(addon => addon.TransportUrl == slot.TransportUrl))
                .OfType<AddonDescriptor>()
                .ToArray();
        }
        await accountApiClient.SetAddonCollectionAsync(authKey, addons, cancellationToken);
    }

    private sealed record InstalledAddonSlot(Uri TransportUrl, AddonDescriptor? Descriptor)
    {
        public static InstalledAddonSlot Loaded(AddonDescriptor descriptor) =>
            new(descriptor.TransportUrl, descriptor);

        public static InstalledAddonSlot NotLoaded(Uri transportUrl) =>
            new(transportUrl, Descriptor: null);

        public bool IsEmptyFor(Uri transportUrl) =>
            Descriptor is null && TransportUrl == transportUrl;
    }
}

internal enum AddonInstallOutcome
{
    Installed,

    // The review turned the addon down.
    Declined,

    // A sign-out or sign-in reset the list before the install could apply.
    AccountChanged,
}
