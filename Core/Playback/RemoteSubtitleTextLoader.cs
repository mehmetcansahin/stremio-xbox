using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Networking;
using Stremio.Torrents;

namespace Stremio.Playback;

/// <summary>
/// What became of one addon or sidecar subtitle download.
/// </summary>
public enum RemoteSubtitleTextOutcome
{
    Decoded,
    NotDownloadable,
    NotPlainText,
    NotUnicode,
    HttpError,
    TooLarge,
    TimedOut,
    Failed,
}

/// <summary>
/// The downloaded subtitle and what became of it.
/// </summary>
public sealed record RemoteSubtitleText(
    RemoteSubtitleTextOutcome Outcome,
    SubtitleTextDecodeResult? Decoded = null,
    string? Detail = null)
{
    /// <summary>The downloaded bytes of a file that is not a plain-text subtitle.</summary>
    public byte[]? Undecoded { get; init; }

    /// <summary>
    /// The bytes for TimedTextSource.CreateFromStream: UTF-8 with a BOM when
    /// decoded, the downloaded bytes unchanged for a legacy code page or a
    /// non-text format, null when nothing usable was downloaded.
    /// </summary>
    public byte[]? Data => Outcome switch
    {
        RemoteSubtitleTextOutcome.Decoded or RemoteSubtitleTextOutcome.NotUnicode => Decoded?.Data,
        RemoteSubtitleTextOutcome.NotPlainText => Undecoded,
        _ => null,
    };

    // For diagnostics. It never contains the URL: Torrentio and debrid keys
    // live in addon URL paths.
    public string Describe()
    {
        string description = $"outcome={Outcome}";
        if (Decoded is { } decoded)
        {
            description += string.Create(
                CultureInfo.InvariantCulture,
                $" source={decoded.SourceEncoding} bytes={decoded.Data.Length}");
        }
        return Detail is null ? description : $"{description} {Detail}";
    }
}

/// <summary>
/// Downloads addon and sidecar subtitles in the app so that
/// <see cref="SubtitleTextDecoder"/> sees their bytes. With
/// TimedTextSource.CreateFromUri Windows fetches the file itself and guesses
/// the encoding of a file without a BOM. OpenSubtitles v3 serves BOM-less
/// UTF-8 for every language, and Windows read the same kind of Russian file
/// (Sintel.ru.srt) as cp1252. A file that does not decode to Unicode, or is
/// not a plain-text format, comes back as downloaded; a failed download
/// comes back without data, and the subtitle is not offered.
/// </summary>
public sealed class RemoteSubtitleTextLoader
{
    public const int MaximumBytes = (int)TorrentSubtitleSelector.MaximumSubtitleBytes;
    public const int MaximumConcurrentDownloads = 4;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    private readonly Func<Uri, CancellationToken, Task<StremioHttpBinaryResponse>> download;
    private readonly TimeSpan timeout;
    private readonly SemaphoreSlim downloadSlots;

    public RemoteSubtitleTextLoader(
        Func<Uri, CancellationToken, Task<StremioHttpBinaryResponse>> download,
        TimeSpan? timeout = null,
        int maximumConcurrentDownloads = MaximumConcurrentDownloads)
    {
        ArgumentNullException.ThrowIfNull(download);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumConcurrentDownloads);
        this.download = download;
        this.timeout = timeout ?? DefaultTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(this.timeout, TimeSpan.Zero);
        downloadSlots = new SemaphoreSlim(
            maximumConcurrentDownloads,
            maximumConcurrentDownloads);
    }

    // The packaged QA fixture (ms-appx) is not an HTTP resource.
    public static bool CanDownload(Uri url) =>
        url.IsAbsoluteUri &&
        (string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(url.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Throws <see cref="OperationCanceledException"/> only when
    /// <paramref name="cancellationToken"/> is cancelled. Every other failure
    /// is an outcome without data.
    /// </summary>
    public async Task<RemoteSubtitleText> LoadAsync(
        Uri url,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!CanDownload(url))
            return new(RemoteSubtitleTextOutcome.NotDownloadable);

        StremioHttpBinaryResponse response;
        await downloadSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The deadline starts with the download, not with the wait for a slot.
            using var deadline =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);
            try
            {
                response = await download(url, deadline.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (
                exception is OperationCanceledException or TimeoutException &&
                !cancellationToken.IsCancellationRequested)
            {
                return new(RemoteSubtitleTextOutcome.TimedOut);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return new(
                    RemoteSubtitleTextOutcome.Failed,
                    Detail: $"error={exception.GetType().Name}");
            }
        }
        finally
        {
            downloadSlots.Release();
        }

        if (!response.IsSuccessStatusCode)
        {
            return new(
                RemoteSubtitleTextOutcome.HttpError,
                Detail: string.Create(
                    CultureInfo.InvariantCulture,
                    $"status={response.StatusCode}"));
        }
        if (response.Content.Length > MaximumBytes)
            return new(RemoteSubtitleTextOutcome.TooLarge);
        if (!SubtitleTextDecoder.AppliesTo(url, response.ContentType))
            return new(RemoteSubtitleTextOutcome.NotPlainText) { Undecoded = response.Content };

        SubtitleTextDecodeResult text =
            SubtitleTextDecoder.NormalizeToUtf8WithBom(response.Content);
        return new(
            text.IsUtf8WithBom
                ? RemoteSubtitleTextOutcome.Decoded
                : RemoteSubtitleTextOutcome.NotUnicode,
            text);
    }
}
