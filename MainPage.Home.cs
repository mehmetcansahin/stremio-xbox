using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Addons;
using Stremio.Catalog;
using Stremio.Presentation;
using Windows.ApplicationModel.ExtendedExecution;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace Stremio
{
    public sealed partial class MainPage
    {
        private Exception? lastOfficialCatalogException;

        private void StartShellCatalogStartup()
        {
            if (shellCancellation is null || shellCancellation.IsCancellationRequested)
                return;

            var replacement = CancellationTokenSource.CreateLinkedTokenSource(
                shellCancellation.Token);
            CancellationTokenSource? previous = shellStartupCancellation;
            shellStartupCancellation = replacement;
            previous?.Cancel();
            previous?.Dispose();
            // Details opened until the restore ends (a cold protocol link
            // opens right after this) load the rating, the sources and a meta
            // that kept the catalog preview again then.
            detailsRequests.BeginStartupRestore();
            _ = InitializeAddonProfileAndHomeAsync(replacement.Token);
        }

        private async Task InitializeAddonProfileAndHomeAsync(
            CancellationToken cancellationToken)
        {
            using ExtendedExecutionSession? startupExecution =
                await TryRequestStartupExecutionAsync();
            var posterLoadCompletion = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            initialPosterLoadCompletion = posterLoadCompletion;
            try
            {
                SetHomeCatalogStatus(
                    Localized("CatalogLoadingStatus", "Catalog still loading..."),
                    canRetry: false);
                await RestoreInstalledAddonsAsync(cancellationToken);
                await AppendRuntimeDiagnosticAsync("Local addon restore completed", exception: null);
                await RefreshOfficialAddonsAsync(cancellationToken);
                await AppendRuntimeDiagnosticAsync("Official addon manifests refreshed", exception: null);
                await RestoreAccountSessionAsync(cancellationToken);
                await AppendRuntimeDiagnosticAsync("Account restore completed", exception: null);
                cancellationToken.ThrowIfCancellationRequested();
                RefreshInstalledAddonCards();
                ReloadMediaDetailsAfterStartupRestore();
                await AppendRuntimeDiagnosticAsync("Home catalog request started", exception: null);
                await LoadHomeAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                await LoadLibraryNotificationsAsync(cancellationToken);
                await AppendRuntimeDiagnosticAsync("Library notifications refreshed", exception: null);
                await AppendRuntimeDiagnosticAsync("Shell catalog startup completed", exception: null);

                Task posterLoadTimeout = Task.Delay(
                    TimeSpan.FromSeconds(18),
                    cancellationToken);
                Task completed = await Task.WhenAny(
                    posterLoadCompletion.Task,
                    posterLoadTimeout);
                cancellationToken.ThrowIfCancellationRequested();
                await AppendRuntimeDiagnosticAsync(
                    completed == posterLoadCompletion.Task
                        ? "Initial poster load completed during startup execution"
                        : "Initial poster load timed out during startup execution",
                    exception: null);
            }
            finally
            {
                if (ReferenceEquals(initialPosterLoadCompletion, posterLoadCompletion))
                    initialPosterLoadCompletion = null;
                await AppendRuntimeDiagnosticAsync(
                    "Startup extended execution released",
                    exception: null);
            }
        }

        private static async Task<ExtendedExecutionSession?> TryRequestStartupExecutionAsync()
        {
            var session = new ExtendedExecutionSession
            {
                Reason = ExtendedExecutionReason.Unspecified,
                Description = "Loading Stremio catalogs",
            };
            try
            {
                ExtendedExecutionResult result = await session.RequestExtensionAsync();
                await AppendRuntimeDiagnosticAsync(
                    $"Startup extended execution: {result}",
                    exception: null);
#if DEBUG
                DebugNetworkTrace.TryAppend(
                    $"Startup extended execution: {result}");
#endif
                if (result == ExtendedExecutionResult.Allowed)
                    return session;
            }
            catch (Exception exception)
            {
                await AppendRuntimeDiagnosticAsync(
                    "Startup extended execution request failed",
                    exception);
            }

            session.Dispose();
            return null;
        }

        private async Task RefreshOfficialAddonsAsync(CancellationToken cancellationToken)
        {
            lastOfficialCatalogException = null;
            await addonService.RefreshOfficialAddonsAsync(
                exception => lastOfficialCatalogException ??= exception,
                cancellationToken);
        }

        private async Task<bool> LoadHomeAsync(CancellationToken cancellationToken)
        {
            StremioHomeCatalogLoad load = homeCatalogService.Begin(cancellationToken);
            // An empty Board shows each row as soon as its catalog answers; a
            // Board that already has rows keeps them until the set is complete.
            bool published = await homeCatalogService.LoadHomeAsync(
                load,
                CreateCatalogCoordinator,
                showRowsAsTheyArrive: HomeCatalogRows.Count == 0,
                (index, row) => _ = Dispatcher.RunAsync(
                    CoreDispatcherPriority.Normal,
                    () => ShowArrivedHomeCatalogRow(load, index, row)),
                exception => lastOfficialCatalogException ??= exception);
            if (!published)
                return false;

            StremioHomeCatalogOutcome outcome = load.Outcome;
            if (load.Board is not null)
            {
                // Rows whose dispatch is still queued show now; those queued
                // callbacks then find their catalog already settled.
                for (int index = 0; index < load.Rows.Count; index++)
                    ShowArrivedHomeCatalogRow(load, index, load.Rows[index]);
            }
            else
            {
                StremioHomeCatalogService.ReplaceShownRows(
                    load,
                    HomeCatalogRows,
                    CreateHomeCatalogRowViewModel);
            }

            if (outcome == StremioHomeCatalogOutcome.Populated)
            {
                HomeCatalogStatusPanel.Visibility = Visibility.Collapsed;
                await AppendRuntimeDiagnosticAsync(
                    $"Home catalog loaded: rows={HomeCatalogRows.Count}, items={HomeCatalogRows.Sum(row => row.Items.Count)}",
                    exception: null);
            }
            else if (outcome == StremioHomeCatalogOutcome.Empty)
            {
                SetHomeCatalogStatus(
                    Localized(
                        "CatalogEmptyStatus",
                        "This addon returned empty content."),
                    canRetry: false);
                await AppendRuntimeDiagnosticAsync(
                    "Home catalogs returned an empty result",
                    exception: null);
            }
            else
            {
                SetHomeCatalogStatus(
                    NetworkAwareFailureMessage(
                        "CatalogLoadFailedStatus",
                        "The content did not load, error occurred."),
                    canRetry: true);
                await AppendRuntimeDiagnosticAsync(
                    "Home catalog returned no remote items",
                    lastOfficialCatalogException);
            }

            return homeCatalogService.IsCurrent(load);
        }

        // Runs on the UI thread for each catalog of a progressive Board load.
        private void ShowArrivedHomeCatalogRow(
            StremioHomeCatalogLoad load,
            int index,
            StremioHomeCatalogRow row)
        {
            if (!homeCatalogService.ShowArrivedRow(load, index, row, HomeCatalogRows, CreateHomeCatalogRowViewModel))
                return;
            StremioHomeCatalogBoard board = load.Board!;
            if (board.ShownCount == 1)
            {
                HomeCatalogStatusPanel.Visibility = Visibility.Collapsed;
                _ = AppendRuntimeDiagnosticAsync(
                    $"Home catalog first row shown: settled={board.SettledCount}/{board.CatalogCount}",
                    exception: null);
            }
        }

        private StremioHomeCatalogRowViewModel CreateHomeCatalogRowViewModel(
            StremioHomeCatalogRow row)
        {
            var rowViewModel = new StremioHomeCatalogRowViewModel(
                StremioHomeCatalogService.ShownPart(row));
            SynchronizeLibraryFlags(rowViewModel.Items);
            return rowViewModel;
        }

        private async void HomeCatalogRetryButton_Click(object sender, RoutedEventArgs e)
        {
            if (shellCancellation is null)
                return;

            HomeCatalogRetryButton.IsEnabled = false;
            SetHomeCatalogStatus(
                Localized("CatalogLoadingStatus", "Catalog still loading..."),
                canRetry: false);
            await LoadHomeAsync(shellCancellation.Token);
        }

        private void SetHomeCatalogStatus(string message, bool canRetry)
        {
            HomeCatalogStatusText.Text = message;
            HomeCatalogRetryButton.Visibility = canRetry
                ? Visibility.Visible
                : Visibility.Collapsed;
            HomeCatalogRetryButton.IsEnabled = canRetry;
            HomeCatalogStatusPanel.Visibility = Visibility.Visible;
        }

        private async void HomeCatalogSeeAllButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: StremioHomeCatalogRowViewModel row })
                return;

            PopulateDiscoverFilters(row.Route);
            NavigateToShellView(ShellView.Discover);
            await LoadDiscoverAsync();
        }

        private async Task RestoreHomeCatalogsAsync()
        {
            searchUsesHomeRows = false;
            NavigateToShellView(ShellView.Home);
            SearchResultItems.Clear();
            bool published = await LoadHomeAsync(shellCancellation?.Token ?? CancellationToken.None);
            if (published)
                UpdateContinueWatchingVisibility();
        }
    }
}
