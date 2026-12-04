using System;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Diagnostics;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace Stremio.Presentation;

/// <summary>
/// Loads poster and addon-logo artwork into the recycled <see cref="Image"/>
/// controls of catalog and addon cards. The control's Tag holds the card it
/// currently shows, so a load that finishes after recycling is dropped.
/// Posters get one delayed retry per card. Must be called on the UI thread.
/// </summary>
internal sealed class CardImageLoader
{
    private const string PosterRetryCardResourceKey = "Stremio.PosterRetryCard";
    private const string PosterRetryCountResourceKey = "Stremio.PosterRetryCount";
    private readonly RemoteImagePipeline imagePipeline;
    private readonly Func<CancellationToken> currentShellToken;
    private readonly RuntimeDiagnosticSink appendDiagnosticAsync;

    public CardImageLoader(
        RemoteImagePipeline imagePipeline,
        Func<CancellationToken> currentShellToken,
        RuntimeDiagnosticSink appendDiagnosticAsync)
    {
        ArgumentNullException.ThrowIfNull(imagePipeline);
        ArgumentNullException.ThrowIfNull(currentShellToken);
        ArgumentNullException.ThrowIfNull(appendDiagnosticAsync);
        this.imagePipeline = imagePipeline;
        this.currentShellToken = currentShellToken;
        this.appendDiagnosticAsync = appendDiagnosticAsync;
    }

    /// <returns>
    /// True when the card's logo could not be loaded; the card then shows its
    /// placeholder icon, as stremio-web's addon logo falls back to one.
    /// </returns>
    public async Task<bool> LoadAddonLogoImageAsync(
        Image image,
        StremioAddonCard card)
    {
        try
        {
            if (card.Descriptor.Manifest.LogoUri is not Uri logoUri ||
                !ReferenceEquals(image.Tag, card))
            {
                image.Source = null;
                return false;
            }

            CancellationToken cancellationToken = currentShellToken();
            ImageSource source = await imagePipeline.LoadRemoteImageSourceAsync(
                logoUri,
                decodePixelWidth: 180,
                cancellationToken: cancellationToken);
            if (ReferenceEquals(image.Tag, card))
                image.Source = source;
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception exception)
        {
            await appendDiagnosticAsync("Addon logo load failed", exception);
            return true;
        }
    }

    public async Task LoadPosterImageAsync(
        Image image,
        StremioMediaCard card)
    {
        try
        {
            if (card.Metadata.PosterUri is not Uri posterUri ||
                !ReferenceEquals(image.Tag, card))
            {
                image.Source = null;
                return;
            }

            CancellationToken cancellationToken = currentShellToken();
            ImageSource source = await imagePipeline.LoadRemoteImageSourceAsync(
                posterUri,
                decodePixelWidth: 320,
                cancellationToken: cancellationToken);
            if (!ReferenceEquals(image.Tag, card))
                return;

            image.Source = source;
            await appendDiagnosticAsync(
                $"Poster source applied: {card.Id}",
                exception: null);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine(exception);
            await appendDiagnosticAsync("Poster load failed", exception);
            await RetryPosterImageAsync(image, card);
        }
    }

    public static void ResetPosterRetryCount(Image image) =>
        image.Resources[PosterRetryCountResourceKey] = 0;

    public static void InitializePosterRetryState(
        Image image,
        StremioMediaCard card)
    {
        string? retryCardId = image.Resources.ContainsKey(PosterRetryCardResourceKey)
            ? image.Resources[PosterRetryCardResourceKey] as string
            : null;
        if (string.Equals(retryCardId, card.Id, StringComparison.Ordinal))
            return;

        image.Resources[PosterRetryCardResourceKey] = card.Id;
        image.Resources[PosterRetryCountResourceKey] = 0;
    }

    public async Task RetryPosterImageAsync(
        Image image,
        StremioMediaCard card)
    {
        // A recycled control shows another card now; its image is not ours.
        if (!ReferenceEquals(image.Tag, card))
            return;
        if (card.Metadata.PosterUri is not Uri posterUri)
        {
            image.Source = null;
            return;
        }

        InitializePosterRetryState(image, card);
        int retryCount = image.Resources.ContainsKey(PosterRetryCountResourceKey) &&
            image.Resources[PosterRetryCountResourceKey] is int count
                ? count
                : 0;
        image.Source = null;
        if (retryCount >= 1)
            return;

        image.Resources[PosterRetryCountResourceKey] = retryCount + 1;
        imagePipeline.RemoveCachedImage(posterUri, decodePixelWidth: 320);
        await Task.Delay(TimeSpan.FromMilliseconds(600));
        if (ReferenceEquals(image.Tag, card) &&
            image.Resources.ContainsKey(PosterRetryCardResourceKey) &&
            string.Equals(
                image.Resources[PosterRetryCardResourceKey] as string,
                card.Id,
                StringComparison.Ordinal))
        {
            await LoadPosterImageAsync(image, card);
        }
    }
}
