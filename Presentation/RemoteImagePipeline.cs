using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Diagnostics;
using Stremio.Images;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;

namespace Stremio.Presentation;

/// <summary>
/// Downloads remote artwork through the native byte transport and decodes it
/// into a <see cref="WriteableBitmap"/> at a fixed pixel width. Must be
/// called on the UI thread: the bitmaps are UI objects and the cache is not
/// synchronized.
/// </summary>
internal sealed class RemoteImagePipeline
{
    // Bounded by decoded bytes (BGRA, 4 per pixel) rather than entries: a
    // 1320 px backdrop costs as much as six 320 px posters. 32 MiB still fits
    // the 48 posters the old entry limit kept, but 48 backdrops can no
    // longer pin ~180 MiB.
    private const long DecodedImageCacheByteBudget = 32L * 1024 * 1024;
    private readonly RuntimeDiagnosticSink appendDiagnosticAsync;
    private readonly SemaphoreSlim posterImageLoadGate = new(1, 1);
    private readonly ByteBudgetLruCache<ImageSource> posterImageCache =
        new(DecodedImageCacheByteBudget);
    private readonly CoalescingLoader<ImageSource> remoteImageLoads = new();

    public RemoteImagePipeline(RuntimeDiagnosticSink appendDiagnosticAsync)
    {
        ArgumentNullException.ThrowIfNull(appendDiagnosticAsync);
        this.appendDiagnosticAsync = appendDiagnosticAsync;
    }

    public async Task<ImageSource> LoadRemoteImageSourceAsync(
        Uri imageUri,
        int decodePixelWidth,
        CancellationToken cancellationToken)
    {
        string cacheKey = decodePixelWidth.ToString(CultureInfo.InvariantCulture) +
            "\n" + imageUri.AbsoluteUri;
        if (posterImageCache.TryGetValue(cacheKey, out ImageSource? cachedSource))
            return cachedSource;

        // Callers of the same image share one download and decode, but each
        // waits with its own token: a preview that loses focus must not fail
        // the request made when focus comes back. The load stops once every
        // caller waiting on it has cancelled.
        return await remoteImageLoads.LoadAsync(
            cacheKey,
            sharedCancellationToken => LoadRemoteImageSourceCoreAsync(
                imageUri,
                decodePixelWidth,
                cacheKey,
                sharedCancellationToken),
            cancellationToken);
    }

    public void RemoveCachedImage(Uri imageUri, int decodePixelWidth)
    {
        string cacheKey = decodePixelWidth.ToString(CultureInfo.InvariantCulture) +
            "\n" + imageUri.AbsoluteUri;
        posterImageCache.Remove(cacheKey);
    }

    /// <summary>
    /// Drops the cache's references before a suspend. Bitmaps still shown by
    /// a card stay alive through the card; the rest can be freed.
    /// </summary>
    public void ClearCache() => posterImageCache.Clear();

    private async Task<ImageSource> LoadRemoteImageSourceCoreAsync(
        Uri imageUri,
        int decodePixelWidth,
        string cacheKey,
        CancellationToken cancellationToken)
    {
        await appendDiagnosticAsync(
            $"Remote image load started: {QaDiagnosticRedaction.DescribeEndpoint(imageUri)}",
            exception: null);
        cancellationToken.ThrowIfCancellationRequested();
        using IRandomAccessStream stream = await OpenRemoteImageStreamAsync(
            imageUri,
            cancellationToken);

        // Network transfers for independent posters may run concurrently.
        // Only the WinRT decode/WriteableBitmap stage is serialized because
        // that is the NativeAOT-sensitive portion of the packaged pipeline.
        await posterImageLoadGate.WaitAsync(cancellationToken);
        try
        {
            if (posterImageCache.TryGetValue(cacheKey, out ImageSource? cachedSource))
                return cachedSource;

            using var decodeTimeout =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            decodeTimeout.CancelAfter(TimeSpan.FromSeconds(12));
            BitmapDecoder decoder = await BitmapDecoder
                .CreateAsync(stream)
                .AsTask(decodeTimeout.Token);
            double scale = (double)decodePixelWidth /
                Math.Max(1, decoder.PixelWidth);
            uint decodedWidth = checked((uint)Math.Max(1, decodePixelWidth));
            // Cap the aspect ratio: addon artwork is untrusted, and a 1 px
            // wide, very tall image would otherwise scale to gigabytes of
            // pixels. Real posters and backgrounds are far below 4:1.
            uint decodedHeight = checked((uint)Math.Clamp(
                Math.Round(decoder.PixelHeight * scale),
                1,
                decodedWidth * 4d));
            var transform = new BitmapTransform
            {
                ScaledWidth = decodedWidth,
                ScaledHeight = decodedHeight,
                InterpolationMode = BitmapInterpolationMode.Fant,
            };
            PixelDataProvider provider = await decoder.GetPixelDataAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied,
                    transform,
                    ExifOrientationMode.RespectExifOrientation,
                    ColorManagementMode.ColorManageToSRgb)
                .AsTask(decodeTimeout.Token);
            byte[] pixels = provider.DetachPixelData();
            var downloadedBitmap = new WriteableBitmap(
                checked((int)decodedWidth),
                checked((int)decodedHeight));
            using (Stream destination = downloadedBitmap.PixelBuffer.AsStream())
            {
                await destination.WriteAsync(
                    pixels.AsMemory(),
                    decodeTimeout.Token);
            }
            ImageSource bitmap = downloadedBitmap;
            posterImageCache.Set(cacheKey, bitmap, pixels.LongLength);
            return bitmap;
        }
        finally
        {
            posterImageLoadGate.Release();
        }
    }

    private async Task<IRandomAccessStream> OpenRemoteImageStreamAsync(
        Uri imageUri,
        CancellationToken cancellationToken)
    {
        byte[] imageBytes = await NativeImageDownloader.GetBytesAsync(
            imageUri,
            cancellationToken);
        var stream = new InMemoryRandomAccessStream();
        try
        {
            using var writer = new DataWriter(stream);
            writer.WriteBytes(imageBytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
            stream.Seek(0);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }
}
