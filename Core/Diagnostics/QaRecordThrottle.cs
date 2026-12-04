using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Stremio.Diagnostics;

/// <summary>
/// Rate-limits repeated records from one call site (kind, caller, line).
/// Each site writes its first <see cref="BurstPerWindow"/> records per
/// <see cref="Window"/>; the rest are counted and reported in one
/// <c>suppressed</c> line. On the Xbox a per-poster trace alone filled the
/// whole 2 MiB log in about a minute of browsing. Records without a caller
/// (early, trace, crash, samples) are never throttled. Writer task only.
/// </summary>
public sealed class QaRecordThrottle
{
    public const int BurstPerWindow = 10;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private readonly Dictionary<(string Kind, string Caller, int Line), Site> sites = [];

    /// <summary>
    /// Decides whether <paramref name="record"/> is written. Returns the count
    /// of the site's previous window when this record starts a new one.
    /// </summary>
    public QaSuppressedRecord? Admit(QaDiagnosticRecord record, out bool write)
    {
        if (record is not QaMessageRecord { Caller: { } caller } message)
        {
            write = true;
            return null;
        }

        var key = (record.Kind, caller, message.CallerLine);
        QaSuppressedRecord? summary = null;
        if (!sites.TryGetValue(key, out Site? site))
        {
            site = new Site(record.Utc);
            sites[key] = site;
        }
        else if (record.Utc - site.WindowStart >= Window)
        {
            summary = site.TakeSummary(key, record.Utc);
            site.Restart(record.Utc);
        }

        write = site.Admitted < BurstPerWindow;
        if (write)
            site.Admitted++;
        else
            site.Suppress(message);
        return summary;
    }

    /// <summary>
    /// Reports the counts of windows that have ended, or of every site with
    /// <paramref name="force"/> (flush, shutdown), and forgets ended windows.
    /// </summary>
    public List<QaSuppressedRecord> Sweep(DateTimeOffset now, bool force)
    {
        var summaries = new List<QaSuppressedRecord>();
        var ended = new List<(string, string, int)>();
        foreach (KeyValuePair<(string Kind, string Caller, int Line), Site> entry in sites)
        {
            bool windowEnded = now - entry.Value.WindowStart >= Window;
            if ((windowEnded || force) && entry.Value.TakeSummary(entry.Key, now) is { } summary)
                summaries.Add(summary);
            if (windowEnded)
                ended.Add(entry.Key);
        }
        foreach ((string, string, int) key in ended)
            sites.Remove(key);
        return summaries;
    }

    private sealed class Site(DateTimeOffset windowStart)
    {
        public DateTimeOffset WindowStart { get; private set; } = windowStart;
        public int Admitted { get; set; }
        public long Suppressed { get; private set; }
        private DateTimeOffset firstSuppressed, lastSuppressed;
        private QaMessageRecord? last;

        public void Suppress(QaMessageRecord record)
        {
            if (Suppressed++ == 0)
                firstSuppressed = record.Utc;
            lastSuppressed = record.Utc;
            last = record;
        }

        public QaSuppressedRecord? TakeSummary((string Kind, string Caller, int Line) key, DateTimeOffset now)
        {
            if (Suppressed == 0 || last is null)
                return null;
            var summary = new QaSuppressedRecord(key.Kind, key.Caller, key.Line, Suppressed,
                firstSuppressed, lastSuppressed, last) { Utc = now };
            Suppressed = 0;
            last = null;
            return summary;
        }

        public void Restart(DateTimeOffset windowStart)
        {
            WindowStart = windowStart;
            Admitted = 0;
        }
    }
}

/// <summary>How many records of one call site <see cref="QaRecordThrottle"/> left out.</summary>
public sealed class QaSuppressedRecord(string suppressedKind, string caller, int callerLine,
    long count, DateTimeOffset firstUtc, DateTimeOffset lastUtc, QaMessageRecord last)
    : QaDiagnosticRecord("suppressed")
{
    public string SuppressedKind { get; } = suppressedKind;
    public string Caller { get; } = caller;
    public int CallerLine { get; } = callerLine;
    public long Count { get; } = count;
    public DateTimeOffset FirstUtc { get; } = firstUtc;
    public DateTimeOffset LastUtc { get; } = lastUtc;
    public QaMessageRecord Last { get; } = last;

    public override void WriteFields(Utf8JsonWriter json, string redactionSalt)
    {
        json.WriteString("suppressedKind", SuppressedKind);
        json.WriteString("caller", Caller);
        if (CallerLine > 0)
            json.WriteNumber("callerLine", CallerLine);
        json.WriteNumber("count", Count);
        json.WriteString("firstUtc", FirstUtc);
        json.WriteString("lastUtc", LastUtc);
        json.WriteNumber("burstPerWindow", QaRecordThrottle.BurstPerWindow);
        json.WriteNumber("windowSeconds", QaRecordThrottle.Window.TotalSeconds);
        json.WriteString("lastMessage", QaDiagnosticRedaction.RedactText(Last.Message, redactionSalt));
        if (Last.Exception is { } exception)
            json.WriteString("lastExceptionType", exception.GetType().FullName);
    }
}
