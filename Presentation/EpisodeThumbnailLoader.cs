using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;

namespace Stremio.Presentation;

internal static class EpisodeThumbnailLoader
{
    private const uint TargetWidth = 224;
    private const uint TargetHeight = 124;
    // Bounded: a long series would otherwise keep a decoded thumbnail per
    // episode for the whole session. Failures are not kept, so a transient
    // network error does not hide a thumbnail until the app restarts.
    private const int CacheCapacity = 96;
    private static readonly SemaphoreSlim DecodeGate = new(3, 3);
    private static readonly object CacheGate = new();
    // Insertion order; each entry owns its node, so removing an entry also
    // removes its place in the eviction order.
    private static readonly LinkedList<string> CacheOrder = new();
    private static readonly Dictionary<string, (Task<ImageSource?> Load, LinkedListNode<string> Node)> Cache =
        new(StringComparer.Ordinal);

    public static Task<ImageSource?> LoadBlurredAsync(Uri uri)
    {
        string key = uri.AbsoluteUri;
        lock (CacheGate)
        {
            if (Cache.TryGetValue(key, out var cached))
                return cached.Load;
        }

        Task<ImageSource?> load = LoadCoreAsync(uri);
        lock (CacheGate)
        {
            if (Cache.TryGetValue(key, out var raced))
                return raced.Load;
            Cache[key] = (load, CacheOrder.AddLast(key));
            while (Cache.Count > CacheCapacity && CacheOrder.First is { } oldest)
                RemoveLocked(oldest.Value);
        }
        _ = ForgetFailureAsync(key, load);
        return load;
    }

    private static async Task ForgetFailureAsync(string key, Task<ImageSource?> load)
    {
        // LoadCoreAsync reports every failure as null and never throws.
        if (await load.ConfigureAwait(false) is not null)
            return;
        lock (CacheGate)
        {
            if (Cache.TryGetValue(key, out var current) &&
                ReferenceEquals(current.Load, load))
            {
                RemoveLocked(key);
            }
        }
    }

    private static void RemoveLocked(string key)
    {
        if (Cache.Remove(key, out var removed))
            CacheOrder.Remove(removed.Node);
    }

    private static async Task<ImageSource?> LoadCoreAsync(Uri uri)
    {
        await DecodeGate.WaitAsync();
        try
        {
            // The native download posters use (HTTPS only, 16 MiB cap), not a
            // WinRT fetch of the addon's URL.
            byte[] bytes = await NativeImageDownloader.GetBytesAsync(uri, CancellationToken.None);
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }
            stream.Seek(0);
            BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
            double scale = Math.Min(
                (double)TargetWidth / Math.Max(1, decoder.PixelWidth),
                (double)TargetHeight / Math.Max(1, decoder.PixelHeight));
            uint width = Math.Max(1, (uint)Math.Round(decoder.PixelWidth * scale));
            uint height = Math.Max(1, (uint)Math.Round(decoder.PixelHeight * scale));
            var transform = new BitmapTransform
            {
                ScaledWidth = width,
                ScaledHeight = height,
                InterpolationMode = BitmapInterpolationMode.Fant,
            };
            PixelDataProvider provider = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                transform,
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage);
            byte[] pixels = provider.DetachPixelData();
            BoxBlur(pixels, checked((int)width), checked((int)height), radius: 7);
            BoxBlur(pixels, checked((int)width), checked((int)height), radius: 7);

            var bitmap = new WriteableBitmap(checked((int)width), checked((int)height));
            using Stream destination = bitmap.PixelBuffer.AsStream();
            await destination.WriteAsync(pixels);
            return bitmap;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            DecodeGate.Release();
        }
    }

    private static void BoxBlur(byte[] pixels, int width, int height, int radius)
    {
        byte[] source = (byte[])pixels.Clone();
        int stride = checked(width * 4);
        for (int y = 0; y < height; y++)
        {
            for (int channel = 0; channel < 4; channel++)
            {
                int sum = 0;
                int initialTo = Math.Min(width - 1, radius);
                for (int sample = 0; sample <= initialTo; sample++)
                    sum += source[y * stride + sample * 4 + channel];
                int count = initialTo + 1;
                for (int x = 0; x < width; x++)
                {
                    pixels[y * stride + x * 4 + channel] =
                        checked((byte)(sum / count));
                    int leaving = x - radius;
                    if (leaving >= 0)
                    {
                        sum -= source[y * stride + leaving * 4 + channel];
                        count--;
                    }
                    int entering = x + radius + 1;
                    if (entering < width)
                    {
                        sum += source[y * stride + entering * 4 + channel];
                        count++;
                    }
                }
            }
        }

        source = (byte[])pixels.Clone();
        for (int x = 0; x < width; x++)
        {
            for (int channel = 0; channel < 4; channel++)
            {
                int sum = 0;
                int initialTo = Math.Min(height - 1, radius);
                for (int sample = 0; sample <= initialTo; sample++)
                    sum += source[sample * stride + x * 4 + channel];
                int count = initialTo + 1;
                for (int y = 0; y < height; y++)
                {
                    pixels[y * stride + x * 4 + channel] =
                        checked((byte)(sum / count));
                    int leaving = y - radius;
                    if (leaving >= 0)
                    {
                        sum -= source[leaving * stride + x * 4 + channel];
                        count--;
                    }
                    int entering = y + radius + 1;
                    if (entering < height)
                    {
                        sum += source[entering * stride + x * 4 + channel];
                        count++;
                    }
                }
            }
        }
    }
}
