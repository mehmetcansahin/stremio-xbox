using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Stremio.Torrents;

internal sealed class MetadataDiscoveryTrace
{
    private const int MaximumEvents = 48;
    private readonly object gate = new();
    private readonly Func<DateTimeOffset> utcNow;
    private readonly Queue<string> events = new();
    private DateTimeOffset startedAt;
    private DateTimeOffset lastObservedAt;
    private bool started;
    private string outcome = "Çalışıyor";
    private string metadataSource = "Henüz alınmadı";
    private int specifiedTrackers;
    private int supportedTrackers;
    private string runSalt = string.Empty;
    private int attemptedTrackers;

    public MetadataDiscoveryTrace()
        : this(() => DateTimeOffset.UtcNow)
    {
    }

    internal MetadataDiscoveryTrace(Func<DateTimeOffset> utcNow)
    {
        this.utcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));
    }

    public void Begin(int specifiedTrackers, int supportedTrackers)
    {
        lock (gate)
        {
            startedAt = lastObservedAt = utcNow();
            runSalt = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
            started = true;
            outcome = "Çalışıyor";
            metadataSource = "Henüz alınmadı";
            this.specifiedTrackers = specifiedTrackers;
            this.supportedTrackers = supportedTrackers;
            events.Clear();
            attemptedTrackers = 0;
            AddEventCore($"Keşif başladı; tracker {supportedTrackers}/{specifiedTrackers}");
        }
    }

    public void RecordExactSource(string source, string result)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(result);

        lock (gate)
        {
            if (!started)
                return;

            AddEventCore($"Exact source {Fingerprint(source)} => {Sanitize(result)}");
        }
    }

    public void RecordTrackerAttempt(string tracker, string result)
    {
        lock (gate)
        {
            if (!started) return;
            if (result == "started") attemptedTrackers++;
            AddEventCore($"Metadata tracker#{Fingerprint(tracker)} => {Sanitize(result)}");
        }
    }

    // Keeps the reported duration current between events while discovery polls.
    public void RecordPoll()
    {
        lock (gate)
        {
            if (!started)
                return;

            lastObservedAt = utcNow();
        }
    }

    public void Complete(string source)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);

        lock (gate)
        {
            if (!started)
                return;

            outcome = "Tamamlandı";
            metadataSource = source;
            AddEventCore($"Metadata alındı: {source}");
        }
    }

    public void Cancel()
    {
        lock (gate)
        {
            if (!started || outcome == "Tamamlandı")
                return;

            outcome = "İptal/zaman aşımı";
            AddEventCore("Metadata keşfi iptal edildi veya zaman aşımına uğradı");
        }
    }

    public void Fail(string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);

        lock (gate)
        {
            if (!started)
                return;

            outcome = "Hata";
            AddEventCore($"Metadata keşif hatası: {RedactSensitive(message)}");
        }
    }

    public string Format()
    {
        lock (gate)
        {
            if (!started)
                return string.Empty;

            var culture = CultureInfo.InvariantCulture;
            var text = new StringBuilder();
            text.AppendLine("Metadata keşfi:");
            text.Append("Durum: ").Append(outcome).AppendLine();
            text.Append("Metadata kaynağı: ").Append(metadataSource).AppendLine();
            text.Append("Süre: ")
                .Append((lastObservedAt - startedAt).TotalSeconds.ToString("0.0", culture))
                .AppendLine(" sn");
            text.Append("Tracker: ")
                .Append(specifiedTrackers).Append(" belirtilen, ")
                .Append(supportedTrackers).AppendLine(" desteklenen");
            text.Append("Metadata tracker denemeleri: ").Append(attemptedTrackers).AppendLine();

            if (events.Count > 0)
            {
                text.AppendLine("Son olaylar:");
                foreach (string entry in events)
                    text.Append("- ").AppendLine(entry);
            }

            return text.ToString().TrimEnd();
        }
    }

    private void AddEventCore(string message)
    {
        DateTimeOffset now = utcNow();
        lastObservedAt = now;
        double elapsedSeconds = Math.Max(0, (now - startedAt).TotalSeconds);
        if (events.Count == MaximumEvents)
            events.Dequeue();
        events.Enqueue($"+{elapsedSeconds.ToString("0.0", CultureInfo.InvariantCulture)} sn {message}");
    }

    private static string Sanitize(string value) =>
        value.Replace('\r', ' ').Replace('\n', ' ').Trim();

    private string Fingerprint(string value) =>
        TorrentExperimentRedaction.Fingerprint(value, runSalt);

    private string RedactSensitive(string value)
    {
        string sanitized = Sanitize(value);
        return sanitized.Contains("://", StringComparison.Ordinal) ||
               sanitized.Contains("magnet:", StringComparison.OrdinalIgnoreCase) ||
               sanitized.IndexOfAny(['\\', '/', '@', '?', '&', '=']) >= 0
            ? "redacted_" + Fingerprint(sanitized)
            : sanitized;
    }
}
