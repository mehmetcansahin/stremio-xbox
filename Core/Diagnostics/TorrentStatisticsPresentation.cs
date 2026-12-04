using System.Globalization;
using Stremio.Playback;

namespace Stremio.Diagnostics;

public static class TorrentStatisticsPresentation
{
    public const string Unavailable = "—";

    private const long Kibibyte = 1024;
    private const long Mebibyte = 1024 * Kibibyte;
    private const long Gibibyte = 1024 * Mebibyte;

    public static bool IsCurrentSnapshot(
        DiagnosticSnapshot? snapshot,
        PlaybackAttachmentHandle currentHandle,
        bool isTorrentPlaybackActive) =>
        isTorrentPlaybackActive &&
        currentHandle.IsValid &&
        snapshot is not null &&
        snapshot.TorrentPlaybackHandle == currentHandle;

    public static string FormatDownloadRate(long? bytesPerSecond, CultureInfo culture)
    {
        if (bytesPerSecond is not >= 0)
        {
            return Unavailable;
        }

        return bytesPerSecond.Value < Mebibyte
            ? FormatQuantity(bytesPerSecond.Value / (double)Kibibyte, "KiB/s", culture)
            : FormatQuantity(bytesPerSecond.Value / (double)Mebibyte, "MiB/s", culture);
    }

    public static string FormatPeers(int? connected, int? known, CultureInfo culture) =>
        $"{FormatCount(connected, culture)} / {FormatCount(known, culture)}";

    public static string FormatSessionDownloaded(long? bytes, CultureInfo culture) =>
        FormatBytes(bytes, culture);

    public static string FormatAllocatedCache(long? allocated, long? capacity, CultureInfo culture) =>
        $"{FormatBytes(allocated, culture)} / {FormatBytes(capacity, culture)}";

    public static string FormatVerifiedCache(long? bytes, CultureInfo culture) =>
        FormatBytes(bytes, culture);

    public static string FormatDataSendingPeers(int? count, CultureInfo culture) =>
        FormatCount(count, culture);

    public static string FormatContiguousBytes(long? bytes, CultureInfo culture) =>
        FormatBytes(bytes, culture);

    public static string FormatReportedBuffer(double? seconds, CultureInfo culture)
    {
        if (seconds is not >= 0 || !double.IsFinite(seconds.Value))
        {
            return Unavailable;
        }

        return FormatQuantity(seconds.Value, "s", culture);
    }

    public static string FormatEvictedPieces(long? count, CultureInfo culture) =>
        FormatCount(count, culture);

    public static string FormatRedownloadedPieces(long? count, CultureInfo culture) =>
        FormatCount(count, culture);

    private static string FormatBytes(long? bytes, CultureInfo culture)
    {
        if (bytes is not >= 0)
        {
            return Unavailable;
        }

        return bytes.Value < Gibibyte
            ? FormatQuantity(bytes.Value / (double)Mebibyte, "MiB", culture)
            : FormatQuantity(bytes.Value / (double)Gibibyte, "GiB", culture);
    }

    private static string FormatCount(long? count, CultureInfo culture) =>
        count is >= 0 ? count.Value.ToString("N0", culture) : Unavailable;

    private static string FormatQuantity(double value, string unit, CultureInfo culture) =>
        $"{value.ToString("0.#", culture)} {unit}";
}
