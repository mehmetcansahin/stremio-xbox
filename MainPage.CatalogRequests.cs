using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using Stremio.Addons;
using Stremio.Catalog;
using Stremio.Lifecycle;
using Stremio.Presentation;

namespace Stremio
{
    public sealed partial class MainPage
    {
        // The Board, Discover and Search each have their own latest-request
        // scope: a newer request cancels the older one of the same view only.
        private readonly StremioHomeCatalogService homeCatalogService =
            new(AppendRuntimeDiagnosticAsync);
        // Discover owns its request scope. Sharing the catalog scope with
        // Search let a search cancel a page load and leave paging disabled.
        private readonly StremioDiscoverCatalogService discoverCatalogService = new();
        // A text search, an invalid link and a pasted link (also the profile
        // menu's clipboard link) share Search's scope.
        private readonly StremioSearchCatalogService searchCatalogService = new();

        private StremioCatalogCoordinator CreateCatalogCoordinator() =>
            new(addonProtocolClient, addonService.InstalledAddons.ToArray(), ReportShellHttpStage);

        private LatestRequest BeginSearchRequest() =>
            searchCatalogService.Begin(shellCancellation?.Token ?? CancellationToken.None);

        private void CancelCatalogRequests()
        {
            homeCatalogService.CancelCurrent();
            discoverCatalogService.CancelCurrent();
            searchCatalogService.CancelCurrent();
        }

        // Discover and Search show a first page through here. The same titles
        // keep their cards, so the focused card and the scroll position stay.
        private static void ReplaceCards(
            ObservableCollection<StremioMediaCard> target,
            IEnumerable<AddonMetaPreview> source)
        {
            StremioMediaCard[] replacements = source
                .Select(preview => new StremioMediaCard(preview))
                .ToArray();
            bool unchanged = StremioCatalogTitles.SameTitles(
                target.Select(card => card.Metadata).ToArray(),
                replacements.Select(card => card.Metadata).ToArray());
            if (unchanged)
                return;

            if (target.Count > 0)
                target.Clear();
            foreach (StremioMediaCard card in replacements)
                target.Add(card);
        }
    }
}
