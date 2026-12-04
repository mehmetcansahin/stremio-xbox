using System;
using System.Globalization;
using System.Text;
using Stremio.State;

namespace Stremio.Diagnostics;

public sealed record ErrorDetailsSnapshot(
    DateTimeOffset ObservedAt,
    PrototypePhase Phase,
    PrototypeErrorCode ErrorCode,
    string Message,
    long DownloadBytesPerSecond,
    int ConnectedPeers,
    int KnownPeers,
    double BufferProgressPercent,
    double DownloadProgressPercent,
    long CacheBytes,
    long CacheLimitBytes,
    long SessionStorageBytes,
    long SessionStorageLimitBytes,
    string MetadataDiscovery = "");

public sealed class ErrorDetailsCapture
{
    public ErrorDetailsSnapshot? Current { get; private set; }

    /// <summary>
    /// True once the user has left the page that showed the current error.
    /// Later snapshots of that error stay hidden until <see cref="Clear"/>,
    /// which runs when the error ends or a different error replaces it.
    /// </summary>
    public bool IsDismissed { get; private set; }

    public ErrorDetailsSnapshot? Observe(
        PrototypePhase phase,
        PrototypeErrorCode errorCode,
        string message,
        DiagnosticSnapshot diagnostics,
        DateTimeOffset observedAt)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(diagnostics);

        if (errorCode == PrototypeErrorCode.None)
        {
            Clear();
            return null;
        }

        if (Current is { } current &&
            current.Phase == phase &&
            current.ErrorCode == errorCode &&
            current.Message == message)
        {
            return current;
        }

        Current = new ErrorDetailsSnapshot(
            observedAt,
            phase,
            errorCode,
            message,
            diagnostics.DownloadBytesPerSecond,
            diagnostics.ConnectedPeers,
            diagnostics.KnownPeers,
            diagnostics.BufferProgressPercent,
            diagnostics.DownloadProgressPercent,
            diagnostics.CacheBytes,
            diagnostics.CacheLimitBytes,
            diagnostics.SessionStorageBytes,
            diagnostics.SessionStorageLimitBytes,
            diagnostics.MetadataDiscovery);
        return Current;
    }

    public void Dismiss() => IsDismissed = true;

    public void Clear()
    {
        Current = null;
        IsDismissed = false;
    }
}

public static class ErrorDetailsFormatter
{
    public static string Format(
        ErrorDetailsSnapshot snapshot,
        ErrorDetailsLabels labels)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(labels);

        var culture = CultureInfo.InvariantCulture;
        var text = new StringBuilder();
        text.Append(snapshot.ObservedAt.ToString("yyyy-MM-dd HH:mm:ss zzz", culture)).AppendLine();
        AppendLabel(text, labels.Error).Append(snapshot.ErrorCode).AppendLine();
        AppendLabel(text, labels.Status).Append(snapshot.Phase).AppendLine();
        AppendLabel(text, labels.Message).Append(snapshot.Message).AppendLine();
        AppendLabel(text, labels.Downloads).Append(FormatRate(snapshot.DownloadBytesPerSecond, culture)).AppendLine();
        AppendLabel(text, labels.Peers).Append(snapshot.ConnectedPeers).Append(" / ").Append(snapshot.KnownPeers).AppendLine();
        AppendLabel(text, labels.Buffered).Append(snapshot.BufferProgressPercent.ToString("0.##", culture)).AppendLine("%");
        AppendLabel(text, labels.Downloaded).Append(snapshot.DownloadProgressPercent.ToString("0.##", culture)).AppendLine("%");
        AppendLabel(text, labels.CacheSize).Append(FormatMebibytes(snapshot.CacheBytes, culture)).Append(" / ").Append(FormatMebibytes(snapshot.CacheLimitBytes, culture)).AppendLine(" MiB");
        AppendLabel(text, labels.Sessions).Append(FormatMebibytes(snapshot.SessionStorageBytes, culture)).Append(" / ").Append(FormatMebibytes(snapshot.SessionStorageLimitBytes, culture)).Append(" MiB");
        if (!string.IsNullOrWhiteSpace(snapshot.MetadataDiscovery))
        {
            text.AppendLine();
            text.AppendLine(snapshot.MetadataDiscovery);
        }
        return text.ToString();
    }

    private static StringBuilder AppendLabel(StringBuilder text, string label)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        return text.Append(label.TrimEnd(':')).Append(": ");
    }

    private static string FormatRate(long bytesPerSecond, CultureInfo culture)
    {
        if (bytesPerSecond < 1024)
            return string.Concat(bytesPerSecond.ToString(culture), " B/s");
        if (bytesPerSecond < 1024 * 1024)
            return string.Concat((bytesPerSecond / 1024d).ToString("0.##", culture), " KiB/s");

        return string.Concat((bytesPerSecond / (1024d * 1024)).ToString("0.##", culture), " MiB/s");
    }

    private static string FormatMebibytes(long bytes, CultureInfo culture) =>
        (bytes / (1024d * 1024)).ToString("0.##", culture);
}

public sealed record ErrorDetailsLabels(
    string Error,
    string Status,
    string Message,
    string Downloads,
    string Peers,
    string Buffered,
    string Downloaded,
    string CacheSize,
    string Sessions);
