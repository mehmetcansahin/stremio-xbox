using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Addons;
using Stremio.Diagnostics;
using Stremio.Storage;

namespace Stremio.Account;

/// <summary>
/// The Stremio account on this device: the saved session and signed-in
/// user, sign-in completion and sign-out, the QR link poll, the addon and
/// library sync with the account, and the Trakt addon. The shell keeps the
/// view: dialogs, status text, the profile header, and the local data
/// behind <see cref="IStremioAccountLocalState"/>.
/// </summary>
/// <remarks>
/// Awaits keep the caller's context (no ConfigureAwait(false)): the local
/// data and the installed addons change on the UI thread, as before.
/// </remarks>
internal sealed class StremioAccountService
{
    private readonly IStremioAccountApiClient accountApiClient;
    private readonly IAddonProtocolClient addonProtocolClient;
    private readonly StremioAddonService addonService;
    private readonly StremioLocalStateStore localStateStore;
    private readonly IStremioCredentialStorage credentialStorage;
    private readonly IStremioAccountLocalState localState;
    private readonly RuntimeDiagnosticSink appendDiagnosticAsync;
    private readonly TimeProvider clock;
    private int accountStateGeneration;
    // An auth key was found at the start or saved by a sign-in, and no
    // removal has run since.
    private bool authKeySaved;
    // A removal began and has not cleared this device yet.
    private bool removalPending;

    public StremioAccountService(
        IStremioAccountApiClient accountApiClient,
        IAddonProtocolClient addonProtocolClient,
        StremioAddonService addonService,
        StremioLocalStateStore localStateStore,
        IStremioCredentialStorage credentialStorage,
        IStremioAccountLocalState localState,
        RuntimeDiagnosticSink appendDiagnosticAsync,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(accountApiClient);
        ArgumentNullException.ThrowIfNull(addonProtocolClient);
        ArgumentNullException.ThrowIfNull(addonService);
        ArgumentNullException.ThrowIfNull(localStateStore);
        ArgumentNullException.ThrowIfNull(credentialStorage);
        ArgumentNullException.ThrowIfNull(localState);
        ArgumentNullException.ThrowIfNull(appendDiagnosticAsync);
        this.accountApiClient = accountApiClient;
        this.addonProtocolClient = addonProtocolClient;
        this.addonService = addonService;
        this.localStateStore = localStateStore;
        this.credentialStorage = credentialStorage;
        this.localState = localState;
        this.appendDiagnosticAsync = appendDiagnosticAsync;
        this.clock = clock ?? TimeProvider.System;
    }

    public StremioAccountUser? SignedInUser { get; private set; }

    /// <summary>What this device holds of an account now.</summary>
    public StremioAccountPresence Presence =>
        SignedInUser is not null ? StremioAccountPresence.SignedIn
        : removalPending ? StremioAccountPresence.RemovalPending
        : authKeySaved ? StremioAccountPresence.Saved
        : StremioAccountPresence.None;

    /// <summary>
    /// Runs at the start, before anything reads the local account data: an
    /// account removal that an earlier run began, and an exit or a failure
    /// left halfway, finishes here. Throws
    /// <see cref="StremioCredentialRemovalException"/> or
    /// <see cref="StremioAccountDataRemovalException"/> when it still
    /// cannot, or cannot tell whether one is pending; <see cref="Presence"/>
    /// is then <see cref="StremioAccountPresence.RemovalPending"/> and that
    /// data must stay unread.
    /// </summary>
    public void FinishInterruptedRemoval()
    {
        removalPending = true;
        if (localStateStore.IsAccountRemovalPending())
        {
            credentialStorage.ClearAuthKey();
            localStateStore.ClearAccountData();
            localStateStore.EndAccountRemoval();
        }
        removalPending = false;
    }

    /// <summary>
    /// The saved auth key to restore. Null when none is saved, and then no
    /// user is signed in; null too while a removal is pending, which must
    /// not bring the session back.
    /// </summary>
    public string? LoadSavedSession()
    {
        string? authKey = TryLoadAuthKey();
        authKeySaved = !string.IsNullOrWhiteSpace(authKey);
        if (!authKeySaved)
        {
            SignedInUser = null;
            return null;
        }

        return authKey;
    }

    /// <summary>
    /// The saved auth key for account requests: null when none is saved, or
    /// while a removal is pending, which must not use it.
    /// </summary>
    public string? TryLoadAuthKey() =>
        removalPending ? null : credentialStorage.TryLoadAuthKey();

    /// <summary>
    /// Restores a saved session: the user, then the account's addons and
    /// library, then the Trakt addon. False when a removal or another
    /// sign-in replaced the session meanwhile; a stale response then changes
    /// nothing.
    /// </summary>
    public async Task<bool> RestoreAccountSessionAsync(
        string authKey,
        CancellationToken cancellationToken)
    {
        // A sign-out or another sign-in while the request is in flight
        // resets local state; the stale user must not replace the new one.
        int generation = accountStateGeneration;
        StremioAccountUser user = await accountApiClient.GetUserAsync(authKey, cancellationToken);
        if (generation != accountStateGeneration)
            return false;
        SignedInUser = user;
        await SynchronizeAccountAsync(authKey, cancellationToken);
        await EnsureTraktAddonAsync(cancellationToken);
        return generation == accountStateGeneration;
    }

    /// <summary>
    /// Forgets the session on this device: the saved auth key, the user and
    /// the local account data. The removal is marked first, so the next
    /// start finishes whatever an exit or a failure leaves undone before it
    /// reads that data. Throws <see cref="StremioAccountDataRemovalException"/>,
    /// changing nothing, when the mark cannot be saved. While the saved auth
    /// key cannot be removed it throws
    /// <see cref="StremioCredentialRemovalException"/> and changes nothing
    /// else either: the user and their data stay for this run, and the next
    /// start finishes the removal. When the saved data cannot be cleared it
    /// throws <see cref="StremioAccountDataRemovalException"/> with the key,
    /// the user and the data in view gone; <see cref="Presence"/> stays
    /// <see cref="StremioAccountPresence.RemovalPending"/> until a retry or
    /// the next start clears the rest.
    /// </summary>
    public void ClearAccountSession()
    {
        localStateStore.BeginAccountRemoval();
        credentialStorage.ClearAuthKey();
        SignedInUser = null;
        authKeySaved = false;
        ResetLocalAccountState();
    }

    /// <summary>
    /// Forgets the session on this device as <see cref="ClearAccountSession"/>
    /// does, throwing as that does with nothing sent; the returned task then
    /// ends the session on the server with the auth key it had. An
    /// unreachable server does not undo the sign-out, and null
    /// <paramref name="serverCancellationToken"/> (the shell has stopped)
    /// skips the server.
    /// </summary>
    public Task SignOutAccountAsync(CancellationToken? serverCancellationToken)
    {
        string? authKey = credentialStorage.TryLoadAuthKey();
        ClearAccountSession();
        return !string.IsNullOrWhiteSpace(authKey) &&
            serverCancellationToken is CancellationToken cancellationToken
                ? EndServerSessionAsync(authKey, cancellationToken)
                : Task.CompletedTask;
    }

    // The device has already forgotten the session; the server only hears of it.
    private async Task EndServerSessionAsync(string authKey, CancellationToken cancellationToken)
    {
        try
        {
            await accountApiClient.LogoutAsync(authKey, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            // Offline, the server keeps the session until it expires; the
            // sign-out on this Xbox does not wait for it.
            await appendDiagnosticAsync(
                "Account server logout failed",
                exception,
                nameof(SignOutAccountAsync));
        }
    }

    // Mirrors stremio-core logout and login: the device returns to an empty
    // library and the default addon set. Otherwise the next sign-in merges
    // the previous account's library into the new account and keeps its
    // addon URLs, which can embed debrid or Trakt credentials. The views
    // change first, so none of the old data stays in view when its saved
    // copies cannot be cleared; the removal stays pending until they are.
    private void ResetLocalAccountState()
    {
        accountStateGeneration++;
        removalPending = true;
        localState.ClearLocalAccountData();
        addonService.ResetToDefaultAddons();
        localState.RefreshAfterLocalAccountReset();
        localStateStore.ClearAccountData();
        localStateStore.EndAccountRemoval();
        removalPending = false;
    }

    /// <summary>
    /// Replaces the local data with the account's, then commits the new
    /// session. The previous data is cleared from this device before the
    /// new key is saved: when it cannot be, this throws
    /// <see cref="StremioAccountDataRemovalException"/> with nothing
    /// committed. A failed sync leaves the session committed and is in the
    /// result.
    /// </summary>
    public Task<AccountAuthenticationCompletion> CompleteAccountAuthenticationAsync(
        StremioAccountSession session,
        CancellationToken cancellationToken)
    {
        return AccountAuthenticationCompletionCoordinator.CompleteAsync(
            () =>
            {
                // A new sign-in replaces local data with the account's;
                // anonymous items are not pushed into the account.
                localStateStore.BeginAccountRemoval();
                ResetLocalAccountState();
                credentialStorage.SaveAuthKey(session.AuthKey);
                authKeySaved = true;
                SignedInUser = session.User;
            },
            async token =>
            {
                await SynchronizeAccountAsync(session.AuthKey, token);
                await EnsureTraktAddonAsync(token);
                await localState.LoadLibraryNotificationsAsync(token);
            },
            cancellationToken);
    }

    /// <summary>
    /// Polls a link code until the user completes it on another device.
    /// The session, or null when the code expired first.
    /// <paramref name="showRemainingSeconds"/> runs before each poll.
    /// </summary>
    public async Task<StremioAccountSession?> PollAccountLinkAsync(
        StremioLinkCode linkCode,
        Action<int> showRemainingSeconds,
        CancellationToken token)
    {
        // Count down wall-clock time: a poll can take up to the transport
        // timeout, so counting loop iterations would outlive the code.
        TimeSpan lifetime = TimeSpan.FromMinutes(5);
        long linkStarted = clock.GetTimestamp();
        while (clock.GetElapsedTime(linkStarted) < lifetime)
        {
            int remaining = (int)Math.Ceiling(
                (lifetime - clock.GetElapsedTime(linkStarted)).TotalSeconds);
            showRemainingSeconds(remaining);
            string? authKey = null;
            try
            {
                authKey = await accountApiClient.TryReadLinkAuthKeyAsync(
                    linkCode.Code,
                    token);
            }
            catch (Exception exception) when (
                exception is HttpRequestException or TimeoutException)
            {
                // The transport reports exhausted attempts as a timeout.
                // One slow poll must not abort a link the user is
                // completing on another device.
                await appendDiagnosticAsync("Account link poll failed", exception);
            }

            if (!string.IsNullOrWhiteSpace(authKey))
            {
                StremioAccountUser user = await accountApiClient.GetUserAsync(
                    authKey,
                    token);
                return new StremioAccountSession(authKey, user);
            }

            await Task.Delay(TimeSpan.FromSeconds(2), clock, token);
        }

        return null;
    }

    public static bool LooksLikeEmailAddress(string value)
    {
        int at = value.IndexOf('@');
        int dot = value.LastIndexOf('.');
        return at > 0 && dot > at + 1 && dot < value.Length - 1;
    }

    /// <summary>
    /// Replaces the installed addons with the account's collection, then
    /// merges the local and account libraries both ways.
    /// </summary>
    public async Task SynchronizeAccountAsync(
        string authKey,
        CancellationToken cancellationToken)
    {
        // A sign-out or another sign-in while a request is in flight resets
        // local state; a stale response must not restore the old account.
        int generation = accountStateGeneration;
        await SynchronizeAccountAddonsAsync(authKey, generation, cancellationToken);
        await SynchronizeAccountLibraryAsync(authKey, generation, cancellationToken);
    }

    private async Task SynchronizeAccountAddonsAsync(
        string authKey,
        int generation,
        CancellationToken cancellationToken)
    {
        StremioAddonCollection collection = await accountApiClient.GetAddonCollectionAsync(
            authKey,
            cancellationToken);
        if (generation != accountStateGeneration)
            return;
        addonService.ReplaceAddonCollection(collection.Addons);
        localState.RefreshInstalledAddonCards();
    }

    private async Task SynchronizeAccountLibraryAsync(
        string authKey,
        int generation,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<StremioLibraryItem> remote = await accountApiClient
            .GetLibraryAsync(authKey, cancellationToken);
        if (generation != accountStateGeneration)
            return;
        IReadOnlyList<StremioLibraryItem> local = localState.BuildLocalAccountLibrary();
        StremioLibrarySyncResult plan = StremioLibrarySyncPlanner.Merge(
            local,
            remote);
        if (plan.Push.Count > 0)
        {
            await accountApiClient.PutLibraryAsync(
                authKey,
                plan.Push,
                cancellationToken);
            if (generation != accountStateGeneration)
                return;
            // Progress and marks saved while the push was in flight are newer than the first plan.
            plan = StremioLibrarySyncPlanner.Merge(localState.BuildLocalAccountLibrary(), remote);
        }
        localState.ApplyAccountLibrary(plan.Merged);
    }

    /// <summary>
    /// Disconnects Trakt: the server forgets the Trakt login, and the Trakt
    /// addons leave the installed list. The shell pushes the addon
    /// collection afterwards.
    /// </summary>
    public async Task LogoutTraktAsync(
        string authKey,
        CancellationToken cancellationToken)
    {
        int generation = accountStateGeneration;
        await accountApiClient.LogoutTraktAsync(
            authKey,
            cancellationToken);
        if (generation != accountStateGeneration)
            return;
        addonService.RemoveAddons(StremioTraktAddon.IsTraktAddon);
        localState.RefreshInstalledAddonCards();
        SignedInUser = SignedInUser! with { Trakt = null };
    }

    /// <summary>
    /// Reloads the signed-in user, e.g. after Trakt authentication in the
    /// browser. Null when the session changed while the request was in
    /// flight; the signed-in user is then left alone.
    /// </summary>
    public async Task<StremioAccountUser?> RefreshSignedInUserAsync(
        string authKey,
        CancellationToken cancellationToken)
    {
        int generation = accountStateGeneration;
        StremioAccountUser user = await accountApiClient.GetUserAsync(
            authKey,
            cancellationToken);
        if (generation != accountStateGeneration)
            return null;
        SignedInUser = user;
        return user;
    }

    /// <summary>
    /// Installs the signed-in user's Trakt addon, protected, when their
    /// Trakt login is active and it is not installed yet, and pushes the
    /// addon collection.
    /// </summary>
    public async Task EnsureTraktAddonAsync(CancellationToken cancellationToken)
    {
        if (SignedInUser is not { HasActiveTrakt: true } ||
            string.IsNullOrWhiteSpace(SignedInUser.Id))
        {
            return;
        }

        Uri manifestUri = StremioTraktAddon.BuildTraktAddonUri(SignedInUser.Id);
        if (addonService.InstalledAddons.Any(addon =>
                Uri.Compare(
                    addon.TransportUrl,
                    manifestUri,
                    UriComponents.AbsoluteUri,
                    UriFormat.SafeUnescaped,
                    StringComparison.OrdinalIgnoreCase) == 0))
        {
            return;
        }

        int generation = accountStateGeneration;
        AddonManifest manifest = await addonProtocolClient.GetManifestAsync(
            manifestUri,
            cancellationToken);
        if (generation != accountStateGeneration)
            return;
        addonService.Install(new AddonDescriptor(
            manifest,
            manifestUri,
            IsOfficial: false,
            IsProtected: true));
        localState.RefreshInstalledAddonCards();
        await localState.TryPushAddonCollectionAsync(cancellationToken);
    }
}
