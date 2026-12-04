using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Torrents;

public enum TorrentExperimentRunMode
{
    Cold,
    Warm,
}

public enum TorrentExperimentEventKind
{
    RunStarted,
    MetadataStarted,
    ExactSourceStarted,
    ExactSourceResolved,
    FirstPayloadReceived,
    MetadataResolved,
    PlaybackStarted,
    PrioritiesApplied,
    HeadReady,
    TailRequested,
    PlaybackOpened,
    FirstReadCompleted,
    MediaOpened,
    FirstProgress,
    SeekStarted,
    SeekCompleted,
    StallStarted,
    StallEnded,
    CacheEvicted,
    CleanupStarted,
    CleanupCompleted,
    SamplingFailed,
    RunCompleted,
    RunFailed,
    MetadataTrackerRecovery,
    StreamingTrackerRecovery,
    MetadataCache,
    SelectedFile,
    FirstConnectedPeer,
    ResumeRequested,
    SeekTargetRequested,
    PlaybackStartupFailed,
    LatestSamplePublicationFailed,
}

public enum TorrentExperimentOutcome
{
    Succeeded,
    TimedOut,
    Canceled,
    Failed,
}

public sealed class TorrentExperimentRunContext
{
    private TorrentExperimentRunContext(
        string runId,
        DateTimeOffset startedAtUtc,
        TorrentExperimentOptions options,
        TorrentExperimentRunMode runMode,
        string sourceFingerprint,
        string platform,
        string applicationVersion)
    {
        RunId = runId;
        StartedAtUtc = startedAtUtc;
        Options = options;
        RunMode = runMode;
        SourceFingerprint = sourceFingerprint;
        Platform = platform;
        ApplicationVersion = applicationVersion;
    }

    public string RunId { get; }

    public DateTimeOffset StartedAtUtc { get; }

    public TorrentExperimentOptions Options { get; }

    public TorrentExperimentPreset Preset => Options.Preset;

    public TorrentPerformanceProfile PerformanceProfile => Options.PerformanceProfile;

    public TorrentExperimentRunMode RunMode { get; }

    public string SourceFingerprint { get; }

    public string Platform { get; }

    public string ApplicationVersion { get; }

    public static TorrentExperimentRunContext Create(
        TorrentExperimentOptions options,
        TorrentExperimentRunMode runMode,
        string sourceIdentity,
        string platform,
        string applicationVersion,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(sourceIdentity);
        if (!Enum.IsDefined(runMode))
            throw new ArgumentOutOfRangeException(nameof(runMode));

        TimeProvider clock = timeProvider ?? TimeProvider.System;
        string runId = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        return new TorrentExperimentRunContext(
            runId,
            clock.GetUtcNow(),
            options,
            runMode,
            TorrentExperimentRedaction.Fingerprint(sourceIdentity, runId),
            TorrentExperimentRedaction.NormalizeCode(platform, "unknown"),
            TorrentExperimentRedaction.NormalizeCode(applicationVersion, "unknown"));
    }
}

public sealed class TorrentExperimentSampleSnapshot
{
    public TorrentExperimentSampleSnapshot(
        string managerState,
        int connectedPeers,
        int knownPeers,
        long downloadRateBytesPerSecond,
        long? uploadRateBytesPerSecond,
        long downloadedBytes,
        long? uploadedBytes,
        double progress,
        int? pendingRequests = null,
        long? p2pDownloadedBytes = null,
        long? webSeedDownloadedBytes = null,
        Stremio.Playback.PlaybackDiagnosticObservation? playback = null,
        double? playbackObservationAgeMilliseconds = null,
        Stremio.Playback.MediaReadSnapshot? mediaReads = null,
        TorrentRuntimeSnapshot? cache = null,
        StreamingRequestDiagnostics? streamingRequests = null)
    {
        if (connectedPeers < 0)
            throw new ArgumentOutOfRangeException(nameof(connectedPeers));
        if (knownPeers < 0)
            throw new ArgumentOutOfRangeException(nameof(knownPeers));
        if (downloadRateBytesPerSecond < 0)
            throw new ArgumentOutOfRangeException(nameof(downloadRateBytesPerSecond));
        if (uploadRateBytesPerSecond < 0)
            throw new ArgumentOutOfRangeException(nameof(uploadRateBytesPerSecond));
        if (downloadedBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(downloadedBytes));
        if (uploadedBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(uploadedBytes));
        if (double.IsNaN(progress) || double.IsInfinity(progress))
            throw new ArgumentOutOfRangeException(nameof(progress));
        if (pendingRequests < 0)
            throw new ArgumentOutOfRangeException(nameof(pendingRequests));
        if (p2pDownloadedBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(p2pDownloadedBytes));
        if (webSeedDownloadedBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(webSeedDownloadedBytes));

        ManagerState = TorrentExperimentRedaction.NormalizeCode(managerState, "unknown");
        ConnectedPeers = connectedPeers;
        KnownPeers = knownPeers;
        DownloadRateBytesPerSecond = downloadRateBytesPerSecond;
        UploadRateBytesPerSecond = uploadRateBytesPerSecond;
        DownloadedBytes = downloadedBytes;
        UploadedBytes = uploadedBytes;
        Progress = Math.Clamp(progress, 0, 100);
        PendingRequests = pendingRequests;
        P2PDownloadedBytes = p2pDownloadedBytes;
        WebSeedDownloadedBytes = webSeedDownloadedBytes;
        Playback = playback;
        PlaybackObservationAgeMilliseconds = playbackObservationAgeMilliseconds;
        MediaReads = mediaReads;
        Cache = cache;
        StreamingRequests = streamingRequests;
    }

    public string ManagerState { get; }
    public int ConnectedPeers { get; }
    public int KnownPeers { get; }
    public long DownloadRateBytesPerSecond { get; }
    public long? UploadRateBytesPerSecond { get; }
    public long DownloadedBytes { get; }
    public long? UploadedBytes { get; }
    public double Progress { get; }
    public int? PendingRequests { get; }
    public long? P2PDownloadedBytes { get; }
    public long? WebSeedDownloadedBytes { get; }
    public Stremio.Playback.PlaybackDiagnosticObservation? Playback { get; }
    public DateTimeOffset? RuntimeCapturedAtUtc { get; init; }
    public DateTimeOffset? PlaybackMetadataObservedAtUtc { get; init; }
    public double? PlaybackMetadataObservationAgeMilliseconds { get; init; }
    public double? PlaybackObservationAgeMilliseconds { get; }
    public Stremio.Playback.MediaReadSnapshot? MediaReads { get; }
    public TorrentRuntimeSnapshot? Cache { get; }
    public StreamingRequestDiagnostics? StreamingRequests { get; }
}

public sealed class TorrentExperimentCompletion
{
    public TorrentExperimentCompletion(
        TorrentExperimentOutcome outcome,
        string? outcomeCode = null,
        long? metadataMilliseconds = null,
        long? playbackOpenMilliseconds = null,
        long? firstReadMilliseconds = null,
        long? seekMilliseconds = null,
        long bytesRead = 0,
        long seekBytesRead = 0,
        long? firstProgressMilliseconds = null)
    {
        if (!Enum.IsDefined(outcome))
            throw new ArgumentOutOfRangeException(nameof(outcome));
        ValidateOptionalDuration(metadataMilliseconds, nameof(metadataMilliseconds));
        ValidateOptionalDuration(playbackOpenMilliseconds, nameof(playbackOpenMilliseconds));
        ValidateOptionalDuration(firstReadMilliseconds, nameof(firstReadMilliseconds));
        ValidateOptionalDuration(seekMilliseconds, nameof(seekMilliseconds));
        ValidateOptionalDuration(firstProgressMilliseconds, nameof(firstProgressMilliseconds));
        if (bytesRead < 0)
            throw new ArgumentOutOfRangeException(nameof(bytesRead));
        if (seekBytesRead < 0)
            throw new ArgumentOutOfRangeException(nameof(seekBytesRead));

        Outcome = outcome;
        OutcomeCode = TorrentExperimentRedaction.NormalizeCode(outcomeCode, "none");
        MetadataMilliseconds = metadataMilliseconds;
        PlaybackOpenMilliseconds = playbackOpenMilliseconds;
        FirstReadMilliseconds = firstReadMilliseconds;
        SeekMilliseconds = seekMilliseconds;
        BytesRead = bytesRead;
        SeekBytesRead = seekBytesRead;
        FirstProgressMilliseconds = firstProgressMilliseconds;
    }

    public TorrentExperimentOutcome Outcome { get; }
    public string OutcomeCode { get; }
    public long? MetadataMilliseconds { get; }
    public long? PlaybackOpenMilliseconds { get; }
    public long? FirstReadMilliseconds { get; }
    public long? SeekMilliseconds { get; }
    public long BytesRead { get; }
    public long SeekBytesRead { get; }
    public long? FirstProgressMilliseconds { get; }

    private static void ValidateOptionalDuration(long? value, string parameterName)
    {
        if (value < 0)
            throw new ArgumentOutOfRangeException(parameterName);
    }
}

public sealed class TorrentExperimentRunSummary
{
    internal TorrentExperimentRunSummary(
        TorrentExperimentCompletion completion,
        DateTimeOffset completedAtUtc,
        long elapsedMilliseconds,
        int eventCount,
        int sampleCount,
        long downloadRateP50,
        long downloadRateP95,
        long peakDownloadRate,
        int peakConnectedPeers,
        int peakKnownPeers,
        long finalDownloadedBytes,
        long? finalUploadedBytes,
        long? finalP2PDownloadedBytes,
        long? finalWebSeedDownloadedBytes)
    {
        Completion = completion;
        CompletedAtUtc = completedAtUtc;
        ElapsedMilliseconds = elapsedMilliseconds;
        EventCount = eventCount;
        SampleCount = sampleCount;
        DownloadRateP50 = downloadRateP50;
        DownloadRateP95 = downloadRateP95;
        PeakDownloadRate = peakDownloadRate;
        PeakConnectedPeers = peakConnectedPeers;
        PeakKnownPeers = peakKnownPeers;
        FinalDownloadedBytes = finalDownloadedBytes;
        FinalUploadedBytes = finalUploadedBytes;
        FinalP2PDownloadedBytes = finalP2PDownloadedBytes;
        FinalWebSeedDownloadedBytes = finalWebSeedDownloadedBytes;
    }

    public TorrentExperimentCompletion Completion { get; }
    public DateTimeOffset CompletedAtUtc { get; }
    public long ElapsedMilliseconds { get; }
    public int EventCount { get; }
    public int SampleCount { get; }
    public long DownloadRateP50 { get; }
    public long DownloadRateP95 { get; }
    public long PeakDownloadRate { get; }
    public int PeakConnectedPeers { get; }
    public int PeakKnownPeers { get; }
    public long FinalDownloadedBytes { get; }
    public long? FinalUploadedBytes { get; }
    public long? FinalP2PDownloadedBytes { get; }
    public long? FinalWebSeedDownloadedBytes { get; }
}

public sealed class TorrentExperimentArtifactWriter : IAsyncDisposable
{
    private readonly TorrentExperimentRunContext context;
    private readonly TimeProvider timeProvider;
    private readonly long startedTimestamp;
    private readonly FileStream eventsStream;
    private readonly TorrentDiagnosticsBudget budget;
    private readonly string artifactRoot;
    private readonly FileStream samplesStream;
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly List<long> downloadRates = new();
    private int eventCount;
    private int sampleCount;
    private int peakConnectedPeers;
    private int peakKnownPeers;
    private long peakDownloadRate;
    private long finalDownloadedBytes;
    private long? finalUploadedBytes;
    private long? finalP2PDownloadedBytes;
    private long? finalWebSeedDownloadedBytes;
    private bool completed;
    private bool disposed;
    private long? lastReadTraceOrigin;
    private long lastReadTraceSequence;
    private long? lastTimelineTraceOrigin;
    private long lastTimelineTraceSequence;
    private long latestPublicationFailureCount;
    private long latestPublicationFailureRecordedCount;
    private DateTimeOffset latestPublicationFailureUtc;
    private long latestPublicationFailureElapsedMilliseconds;
    private string? latestPublicationFailureCode;
    private int? latestPublicationFailureHResult;

    private TorrentExperimentArtifactWriter(
        TorrentExperimentRunContext context,
        TimeProvider timeProvider,
        long startedTimestamp,
        string runDirectory,
        FileStream eventsStream,
        FileStream samplesStream, TorrentDiagnosticsBudget budget, string artifactRoot)
    {
        this.context = context;
        this.timeProvider = timeProvider;
        this.startedTimestamp = startedTimestamp;
        RunDirectory = runDirectory;
        this.eventsStream = eventsStream;
        this.samplesStream = samplesStream;
        this.budget = budget;
        this.artifactRoot = artifactRoot;
    }

    public string RunDirectory { get; }

    public static async Task<TorrentExperimentArtifactWriter> CreateAsync(
        string artifactRoot,
        TorrentExperimentRunContext context,
        TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(artifactRoot))
            throw new ArgumentException("Artifact root is required.", nameof(artifactRoot));
        ArgumentNullException.ThrowIfNull(context);

        string root = Path.GetFullPath(artifactRoot);
        Directory.CreateDirectory(root);
        string runDirectory = Path.Combine(
            root,
            $"run-{context.StartedAtUtc:yyyyMMddTHHmmssfffZ}-{context.RunId}");
        Directory.CreateDirectory(runDirectory);

        var budget = TorrentDiagnosticsBudget.RegisterRun(root,runDirectory);
        try
        {
            if (!await TorrentDiagnosticsBudget.WriteFileAsync(root,Path.Combine(runDirectory,"run-context.json"),
                SerializeContext(context),cancellationToken).ConfigureAwait(false))
                throw new IOException("The diagnostic quota cannot fit a new run context.");
            var events = OpenAppendStream(Path.Combine(runDirectory,"events.ndjson"));
            try
            {
                var samples = OpenAppendStream(Path.Combine(runDirectory,"samples.ndjson"));
                TimeProvider clock = timeProvider ?? TimeProvider.System;
                return new TorrentExperimentArtifactWriter(context,clock,clock.GetTimestamp(),runDirectory,events,samples,budget,root);
            }
            catch { await events.DisposeAsync().ConfigureAwait(false); throw; }
        }
        catch { budget.Dispose(); throw; }
    }

    public async ValueTask RecordEventAsync(
        TorrentExperimentEventKind kind,
        string? code = null,
        long? value = null,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(kind))
            throw new ArgumentOutOfRangeException(nameof(kind));

        DateTimeOffset timestamp = timeProvider.GetUtcNow();
        byte[] payload = SerializeEvent(
            timestamp,
            ElapsedMilliseconds(timestamp),
            kind,
            TorrentExperimentRedaction.NormalizeCode(code, "none"),
            value);

        await writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfClosed();
            if (await budget.AppendAsync(eventsStream,payload,cancellationToken).ConfigureAwait(false)) eventCount++;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async ValueTask RecordSampleAsync(
        TorrentExperimentSampleSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        DateTimeOffset timestamp = timeProvider.GetUtcNow();

        await writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfClosed();
            long readsAfter = lastReadTraceOrigin == snapshot.MediaReads?.TraceOriginTimestamp
                ? lastReadTraceSequence : 0;
            long timelineAfter = lastTimelineTraceOrigin == snapshot.Playback?.TimelineTrace?.OriginTimestamp
                ? lastTimelineTraceSequence : 0;
            byte[] payload = SerializeSample(timestamp, ElapsedMilliseconds(timestamp), snapshot,
                readsAfter, timelineAfter);
            bool historyRecorded = await budget.AppendAsync(samplesStream,payload,cancellationToken).ConfigureAwait(false);
            // AppendAsync has committed the history line. Commit its summary
            // counters before any further cancellable I/O so sampler shutdown
            // cannot leave the summary behind the durable history.
            if (historyRecorded)
            {
                if (snapshot.MediaReads is { } reads)
                {
                    lastReadTraceOrigin = reads.TraceOriginTimestamp;
                    lastReadTraceSequence = reads.RecentCompletedReads.LastOrDefault()?.Sequence ?? readsAfter;
                }
                if (snapshot.Playback?.TimelineTrace is { } timeline)
                {
                    lastTimelineTraceOrigin = timeline.OriginTimestamp;
                    lastTimelineTraceSequence = timeline.Points.LastOrDefault()?.Sequence ?? timelineAfter;
                }
                sampleCount++;
                downloadRates.Add(snapshot.DownloadRateBytesPerSecond);
                peakDownloadRate = Math.Max(peakDownloadRate, snapshot.DownloadRateBytesPerSecond);
                peakConnectedPeers = Math.Max(peakConnectedPeers, snapshot.ConnectedPeers);
                peakKnownPeers = Math.Max(peakKnownPeers, snapshot.KnownPeers);
                finalDownloadedBytes = snapshot.DownloadedBytes;
                finalUploadedBytes = snapshot.UploadedBytes;
                finalP2PDownloadedBytes = snapshot.P2PDownloadedBytes;
                finalWebSeedDownloadedBytes = snapshot.WebSeedDownloadedBytes;
            }
            // Append history has a lifetime quota. Retain a small, timestamped
            // current observation in the reserved evidence space after it fills.
            // Serialization/capture/history errors still terminate sampling.
            // Only publication to this writer-owned path can recover on the
            // next periodic sample; never retry or re-stamp the old payload.
            byte[] latest = SerializeLatestSample(timestamp, ElapsedMilliseconds(timestamp), snapshot, historyRecorded);
            try
            {
                bool published = await TorrentDiagnosticsBudget.WriteFileAsync(artifactRoot,
                    Path.Combine(RunDirectory, "latest-sample.json"), latest,
                    cancellationToken).ConfigureAwait(false);
                if (!published)
                    RecordLatestPublicationFailure("quota", null, cancellationToken);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                RecordLatestPublicationFailure(error.GetType().Name, error.HResult, cancellationToken);
            }
            await TryRecordLatestPublicationFailureAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            writeGate.Release();
        }
    }

    private void RecordLatestPublicationFailure(string code, int? hResult, CancellationToken token)
    {
        // A file error racing an intentional Stop is not a sampling failure.
        token.ThrowIfCancellationRequested();
        latestPublicationFailureCount = Math.Min(latestPublicationFailureCount, long.MaxValue - 1) + 1;
        latestPublicationFailureUtc = timeProvider.GetUtcNow();
        latestPublicationFailureElapsedMilliseconds = ElapsedMilliseconds(latestPublicationFailureUtc);
        latestPublicationFailureCode = code;
        latestPublicationFailureHResult = hResult;
    }

    private async Task TryRecordLatestPublicationFailureAsync(CancellationToken token)
    {
        if (latestPublicationFailureCount == latestPublicationFailureRecordedCount)
            return;
        token.ThrowIfCancellationRequested();
        byte[] evidence = Serialize(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("schema", "stremio.torrent-experiment.event.v1");
            writer.WriteString("timestampUtc", latestPublicationFailureUtc);
            writer.WriteNumber("elapsedMilliseconds", latestPublicationFailureElapsedMilliseconds);
            writer.WriteString("kind", nameof(TorrentExperimentEventKind.LatestSamplePublicationFailed));
            writer.WriteString("code", latestPublicationFailureCode);
            WriteLatestPublicationFailure(writer);
            writer.WriteEndObject();
        }, indented: false);
        try
        {
            if (await budget.AppendAsync(eventsStream, evidence, token).ConfigureAwait(false))
            {
                eventCount++;
                latestPublicationFailureRecordedCount = latestPublicationFailureCount;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            token.ThrowIfCancellationRequested();
            // Keep bounded cumulative state for the next fresh latest/summary
            // even if the event file itself is temporarily inaccessible.
        }
    }

    private void WriteLatestPublicationFailure(Utf8JsonWriter writer)
    {
        if (latestPublicationFailureCount == 0)
            return;
        writer.WriteStartObject("latestSamplePublication");
        writer.WriteString("stage", "latest_sample_publication");
        writer.WriteNumber("failureCount", latestPublicationFailureCount);
        writer.WriteNumber("failureEvidenceRecordedCount", latestPublicationFailureRecordedCount);
        writer.WriteString("lastFailureUtc", latestPublicationFailureUtc);
        writer.WriteNumber("lastFailureElapsedMilliseconds", latestPublicationFailureElapsedMilliseconds);
        writer.WriteString("lastFailureCode", latestPublicationFailureCode);
        WriteNullableInt64(writer, "lastFailureHResult", latestPublicationFailureHResult);
        writer.WriteEndObject();
    }

    public async Task<TorrentExperimentRunSummary> CompleteAsync(
        TorrentExperimentCompletion completion,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(completion);
        await writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfClosed();
            if (completed)
                throw new InvalidOperationException("The experiment run has already completed.");

            DateTimeOffset completedAtUtc = timeProvider.GetUtcNow();
            byte[] completedEvent = SerializeEvent(
                completedAtUtc,
                ElapsedMilliseconds(completedAtUtc),
                completion.Outcome == TorrentExperimentOutcome.Succeeded
                    ? TorrentExperimentEventKind.RunCompleted
                    : TorrentExperimentEventKind.RunFailed,
                completion.OutcomeCode,
                null);
            if (await budget.AppendAsync(eventsStream,completedEvent,cancellationToken).ConfigureAwait(false)) eventCount++;

            var summary = new TorrentExperimentRunSummary(
                completion,
                completedAtUtc,
                ElapsedMilliseconds(completedAtUtc),
                eventCount,
                sampleCount,
                Percentile(downloadRates, 0.50),
                Percentile(downloadRates, 0.95),
                peakDownloadRate,
                peakConnectedPeers,
                peakKnownPeers,
                finalDownloadedBytes,
                finalUploadedBytes,
                finalP2PDownloadedBytes,
                finalWebSeedDownloadedBytes);

            await eventsStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            await samplesStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            await TorrentDiagnosticsBudget.WriteFileAsync(artifactRoot,
                Path.Combine(RunDirectory, "summary.json"),
                SerializeSummary(context, summary),
                cancellationToken).ConfigureAwait(false);
            completed = true;
            return summary;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed)
                return;
            disposed = true;
            try { await eventsStream.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                try { await samplesStream.DisposeAsync().ConfigureAwait(false); }
                finally { budget.Dispose(); }
            }
        }
        finally
        {
            writeGate.Release();
        }
    }

    private long ElapsedMilliseconds(DateTimeOffset timestamp)
    {
        _ = timestamp;
        return Math.Max(
            0,
            (long)timeProvider.GetElapsedTime(startedTimestamp).TotalMilliseconds);
    }

    private void ThrowIfClosed()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (completed)
            throw new InvalidOperationException("The experiment run has already completed.");
    }

    private static FileStream OpenAppendStream(string path)
    {
        return new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.Read,
            // A failed Flush on a buffered stream can retain the old payload
            // and write it again after a file lock clears. Each quota append
            // already flushes a whole record; keep no pending managed bytes.
            bufferSize: 1,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    private static long Percentile(List<long> source, double percentile)
    {
        if (source.Count == 0)
            return 0;
        long[] ordered = source.OrderBy(value => value).ToArray();
        int index = Math.Clamp((int)Math.Ceiling(percentile * ordered.Length) - 1, 0, ordered.Length - 1);
        return ordered[index];
    }

    private static byte[] SerializeContext(TorrentExperimentRunContext value)
    {
        return Serialize(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("schema", "stremio.torrent-experiment.context.v1");
            writer.WriteString("runId", value.RunId);
            writer.WriteString("startedAtUtc", value.StartedAtUtc);
            writer.WriteString("preset", value.Preset.ToString());
            writer.WriteString("performanceProfile", value.PerformanceProfile.ToString());
            writer.WriteString("runMode", value.RunMode.ToString());
            writer.WriteString("sourceFingerprint", value.SourceFingerprint);
            writer.WriteString("platform", value.Platform);
            writer.WriteString("applicationVersion", value.ApplicationVersion);
            writer.WriteStartObject("options");
            writer.WriteStartArray("listenerEndpoints");
            for (int index = 0; index < value.Options.ListenerEndpoints.Count; index++)
                writer.WriteStringValue(value.Options.ListenerEndpoints[index].ToString());
            writer.WriteEndArray();
            writer.WriteNumber("maximumConnections", value.Options.MaximumConnections);
            writer.WriteNumber("maximumHalfOpenConnections", value.Options.MaximumHalfOpenConnections);
            writer.WriteNumber("connectionTimeoutMilliseconds", (long)value.Options.ConnectionTimeout.TotalMilliseconds);
            writer.WriteNumber("maximumUploadRateBytesPerSecond", value.Options.MaximumUploadRateBytesPerSecond);
            writer.WriteNumber("uploadSlots", value.Options.UploadSlots);
            writer.WriteBoolean("rescueBlockedReads", value.Options.RescueBlockedReads);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }, indented: true);
    }

    private static byte[] SerializeEvent(
        DateTimeOffset timestamp,
        long elapsedMilliseconds,
        TorrentExperimentEventKind kind,
        string code,
        long? value)
    {
        return Serialize(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("schema", "stremio.torrent-experiment.event.v1");
            writer.WriteString("timestampUtc", timestamp);
            writer.WriteNumber("elapsedMilliseconds", elapsedMilliseconds);
            writer.WriteString("kind", kind.ToString());
            writer.WriteString("code", code);
            if (value.HasValue)
                writer.WriteNumber("value", value.Value);
            writer.WriteEndObject();
        }, indented: false);
    }

    private static DateTimeOffset? TransportObservedAt(TorrentExperimentSampleSnapshot value) =>
        value.RuntimeCapturedAtUtc is { } captured && value.Cache?.TransportSampleAgeMilliseconds is { } age
            ? captured.AddMilliseconds(-age) : null;

    private static double? AgeAtWrite(DateTimeOffset writtenAt, DateTimeOffset? observedAt, double? capturedAge) =>
        observedAt is { } observed
            ? Math.Max(capturedAge ?? 0, Math.Max(0, (writtenAt - observed).TotalMilliseconds))
            : capturedAge;

    private static void WriteObservationTime(Utf8JsonWriter writer, string name, DateTimeOffset? observedAt)
    {
        if (observedAt is { } observed)
            writer.WriteString(name, observed);
        else
            writer.WriteNull(name);
    }

    private static byte[] SerializeSample(
        DateTimeOffset timestamp,
        long elapsedMilliseconds,
        TorrentExperimentSampleSnapshot value,
        long readsAfterSequence = 0, long timelineAfterSequence = 0)
    {
        return Serialize(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("schema", "stremio.torrent-experiment.sample.v1");
            writer.WriteString("timestampUtc", timestamp);
            writer.WriteNumber("elapsedMilliseconds", elapsedMilliseconds);
            writer.WriteString("managerState", value.ManagerState);
            writer.WriteNumber("connectedPeers", value.ConnectedPeers);
            writer.WriteNumber("knownPeers", value.KnownPeers);
            WriteNullableNumber(writer, "dataSendingPeers", value.Cache?.DataSendingPeers);
            WriteNullableNumber(writer, "peerSampleMilliseconds", value.Cache?.PeerSampleMilliseconds);
            WriteObservationTime(writer, "runtimeCapturedAtUtc", value.RuntimeCapturedAtUtc);
            DateTimeOffset? transportObservedAt = TransportObservedAt(value);
            WriteObservationTime(writer, "transportObservedAtUtc", transportObservedAt);
            WriteNullableNumber(writer, "transportSampleAgeMilliseconds",
                AgeAtWrite(timestamp, transportObservedAt, value.Cache?.TransportSampleAgeMilliseconds));
            WritePieceWait(writer, value.Cache?.PieceWait);
            writer.WriteNumber("downloadRateBytesPerSecond", value.DownloadRateBytesPerSecond);
            WriteOptionalNumber(writer, "uploadRateBytesPerSecond", value.UploadRateBytesPerSecond);
            writer.WriteNumber("downloadedBytes", value.DownloadedBytes);
            WriteOptionalNumber(writer, "uploadedBytes", value.UploadedBytes);
            writer.WriteNumber("progress", value.Progress);
            WriteOptionalNumber(writer, "pendingRequests", value.PendingRequests);
            WriteOptionalNumber(writer, "p2pDownloadedBytes", value.P2PDownloadedBytes);
            WriteOptionalNumber(writer, "webSeedDownloadedBytes", value.WebSeedDownloadedBytes);
            writer.WritePropertyName("playback");
            if (value.Playback is { } playback)
            {
                writer.WriteStartObject();
                writer.WriteString("observedAtUtc", playback.ObservedAtUtc);
                WriteNullableNumber(writer, "observationAgeMilliseconds",
                    AgeAtWrite(timestamp, playback.ObservedAtUtc, value.PlaybackObservationAgeMilliseconds));
                writer.WriteString("state", TorrentExperimentRedaction.NormalizeCode(playback.State, "unknown"));
                writer.WriteNumber("positionSeconds", playback.PositionSeconds);
                writer.WriteNumber("durationSeconds", playback.DurationSeconds);
                writer.WriteNumber("rate", playback.PlaybackRate);
                WriteNullableNumber(writer, "reportedBufferedRangeCount", playback.ReportedBufferedRangeCount);
                WriteNullableNumber(writer, "reportedBufferedAheadSeconds", playback.ReportedBufferedAheadSeconds);
                writer.WriteNumber("appMemoryBytes", playback.AppMemoryBytes);
                writer.WriteNumber("appMemoryLimitBytes", playback.AppMemoryLimitBytes);
                WritePlaybackStalls(writer, playback.Stalls);
                WriteObservationTime(writer, "metadataObservedAtUtc", value.PlaybackMetadataObservedAtUtc);
                WriteNullableNumber(writer, "metadataObservationAgeMilliseconds",
                    AgeAtWrite(timestamp, value.PlaybackMetadataObservedAtUtc, value.PlaybackMetadataObservationAgeMilliseconds));
                WriteTimelineTrace(writer, playback.TimelineTrace, timelineAfterSequence,
                    Stremio.Playback.PlaybackTimelineDiagnostics.MaximumPoints);
                writer.WritePropertyName("torrentBuffer");
                if (playback.TorrentBuffer is { } buffer)
                {
                    writer.WriteStartObject();
                    writer.WriteString("state", buffer.State);
                    WriteObservationTime(writer, "observedAtUtc", buffer.ObservedAtUtc);
                    writer.WriteNumber("epoch", buffer.Epoch);
                    writer.WriteBoolean("hasCurrentRead", buffer.HasCurrentRead);
                    writer.WriteNumber("readPosition", buffer.ReadPosition);
                    writer.WriteNumber("contiguousBytes", buffer.ContiguousBytes);
                    writer.WriteNumber("targetBytes", buffer.TargetBytes);
                    writer.WriteNumber("activePieceWaitMilliseconds", buffer.ActivePieceWaitMilliseconds);
                    WriteNullableNumber(writer, "totalPieceWaitMilliseconds", buffer.TotalPieceWaitMilliseconds);
                    WriteNullableNumber(writer, "totalDiskReadMilliseconds", buffer.TotalDiskReadMilliseconds);
                    writer.WriteEndObject();
                }
                else
                    writer.WriteNullValue();
                writer.WriteEndObject();
            }
            else
                writer.WriteNullValue();
            writer.WritePropertyName("mediaReads");
            if (value.MediaReads is { } reads)
            {
                writer.WriteStartObject();
                writer.WriteString("measurementBoundary", "view_post_generation_validation");
                writer.WriteNumber("completedReads", reads.CompletedReads);
                writer.WriteNumber("completedBytes", reads.CompletedBytes);
                writer.WriteNumber("failedReads", reads.FailedReads);
                writer.WriteNumber("canceledReads", reads.CanceledReads);
                writer.WriteNumber("slowReads", reads.SlowReads);
                writer.WriteNumber("maximumReadMilliseconds", reads.MaximumReadMilliseconds);
                writer.WriteNumber("activeReads", reads.ActiveReads);
                WriteNullableNumber(writer, "oldestActiveReadMilliseconds", reads.OldestActiveReadMilliseconds);
                if (reads.OldestActiveReadPosition is { } position)
                    writer.WriteNumber("oldestActiveReadPosition", position);
                else
                    writer.WriteNull("oldestActiveReadPosition");
                WriteNullableNumber(writer, "lastCompletionAgeMilliseconds", reads.LastCompletionAgeMilliseconds);
                WriteNullableNumber(writer, "firstDataCompletionAgeMilliseconds", reads.FirstDataCompletionAgeMilliseconds);
                writer.WriteNumber("totalReadMilliseconds", reads.TotalReadMilliseconds);
                writer.WriteNumber("callerCanceledReads", reads.CallerCanceledReads);
                writer.WriteNumber("seekCanceledReads", reads.SeekCanceledReads);
                writer.WriteNumber("viewDisposedCanceledReads", reads.ViewDisposedCanceledReads);
                writer.WriteNumber("ownerDisposedCanceledReads", reads.OwnerDisposedCanceledReads);
                writer.WriteNumber("sourceCanceledReads", reads.SourceCanceledReads);
                writer.WriteNumber("staleCompletionReads", reads.StaleCompletionReads);
                writer.WriteNumber("truncatedActiveReads", reads.TruncatedActiveReads);
                writer.WriteStartArray("activeReadDetails");
                foreach (var read in reads.ActiveReadDetails)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("readId", read.ReadId);
                    writer.WriteNumber("viewId", read.ViewId);
                    writer.WriteNumber("generation", read.Generation);
                    writer.WriteNumber("position", read.Position);
                    writer.WriteNumber("requestedBytes", read.RequestedBytes);
                    writer.WriteNumber("ageMilliseconds", read.AgeMilliseconds);
                    writer.WriteString("stage", read.Stage);
                    WriteNullableUInt64(writer, "firstNativeReadId", read.FirstNativeReadId);
                    WriteNullableUInt64(writer, "lastNativeReadId", read.LastNativeReadId);
                    writer.WriteNumber("nativeReadCount", read.NativeReadCount);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                WriteCompletedReadTrace(writer, reads, readsAfterSequence,
                    Stremio.Playback.MediaReadDiagnostics.MaximumCompletedReadDetails);
                writer.WriteEndObject();
            }
            else
                writer.WriteNullValue();
            writer.WritePropertyName("cache");
            if (value.Cache is { } cache)
            {
                writer.WriteStartObject();
                writer.WriteNumber("bytes", cache.CacheBytes);
                WriteNullableInt64(writer, "allocatedBytes", cache.CacheAllocatedBytes);
                WriteNullableInt64(writer, "verifiedBytes", cache.CacheVerifiedBytes);
                writer.WriteNumber("limitBytes", cache.CacheLimitBytes);
                writer.WriteNumber("pinnedPieces", cache.PinnedPieces);
                writer.WriteNumber("evictedPieces", cache.EvictedPieces);
                writer.WriteNumber("redownloadedPieces", cache.RedownloadedPieces);
                writer.WriteNumber("evictedBytes", cache.EvictedBytes);
                writer.WriteNumber("verifiedRedownloadedBytes", cache.VerifiedRedownloadedBytes);
                writer.WriteNumber("rejectedStaleMediaReads", cache.RejectedStaleMediaReads);
                writer.WriteNumber("rejectedStalePeerUploads", cache.RejectedStalePeerUploads);
                writer.WriteEndObject();
            }
            else
                writer.WriteNullValue();
            writer.WritePropertyName("streamingRequests");
            if (value.StreamingRequests is { } requests)
            {
                writer.WriteStartObject();
                writer.WriteNumber("anchorPieceIndex", requests.AnchorPieceIndex);
                writer.WriteNumber("recoveryPieceIndex", requests.RecoveryPieceIndex);
                writer.WriteNumber("rangeStartPieceIndex", requests.RangeStartPieceIndex);
                writer.WriteNumber("rangeEndPieceIndex", requests.RangeEndPieceIndex);
                writer.WriteNumber("currentGeneration", requests.CurrentGeneration);
                writer.WriteNumber("outstandingRequests", requests.OutstandingRequests);
                writer.WriteNumber("requestsInRange", requests.RequestsInRange);
                writer.WriteNumber("requestsOutsideWindow", requests.RequestsOutsideWindow);
                writer.WriteNumber("oldestRequestAgeMilliseconds", requests.OldestRequestAgeMilliseconds);
                writer.WriteNumber("oldestInRangeAgeMilliseconds", requests.OldestInRangeAgeMilliseconds);
                writer.WriteNumber("totalRequests", requests.TotalRequests);
                writer.WriteNumber("totalRecoveryRequests", requests.TotalRecoveryRequests);
                writer.WriteNumber("totalReceivedBlocks", requests.TotalReceivedBlocks);
                writer.WriteNumber("totalCancelledRequests", requests.TotalCancelledRequests);
                writer.WriteNumber("totalRejectedRequests", requests.TotalRejectedRequests);
                writer.WriteNumber("traceTimestampFrequency", requests.TraceTimestampFrequency);
                writer.WriteNumber("traceCapturedTimestamp", requests.TraceCapturedTimestamp);
                writer.WriteNumber("traceFirstSequence", requests.TraceFirstSequence);
                writer.WriteNumber("traceLastSequence", requests.TraceLastSequence);
                writer.WriteNumber("traceDroppedEvents", requests.TraceDroppedEvents);
                writer.WriteNumber("transportDroppedEvents", requests.TransportDroppedEvents);
                writer.WriteStartArray("requests");
                foreach (var request in requests.Requests)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("requestId", request.RequestId);
                    writer.WriteNumber("enqueuedTimestamp", request.EnqueuedTimestamp);
                    WriteNullableInt64(writer, "sendStartedTimestamp", request.SendStartedTimestamp);
                    WriteNullableInt64(writer, "sendCompletedTimestamp", request.SendCompletedTimestamp);
                    writer.WriteNumber("pieceIndex", request.PieceIndex);
                    writer.WriteNumber("blockIndex", request.BlockIndex);
                    writer.WriteNumber("peerNumber", request.PeerNumber);
                    writer.WriteNumber("generation", request.Generation);
                    writer.WriteNumber("ageMilliseconds", request.AgeMilliseconds);
                    writer.WriteNumber("queueDepth", request.QueueDepth);
                    writer.WriteNumber("downloadSpeed", request.DownloadSpeed);
                    writer.WriteBoolean("isChoking", request.IsChoking);
                    writer.WriteBoolean("isDuplicate", request.IsDuplicate);
                    writer.WriteNumber("copyCount", request.CopyCount);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteStartArray("traceEvents");
                foreach (var trace in requests.TraceEvents)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("sequence", trace.Sequence);
                    writer.WriteNumber("timestamp", trace.Timestamp);
                    writer.WriteString("kind", TorrentExperimentRedaction.NormalizeCode(trace.Kind, "unknown"));
                    writer.WriteString("reason", TorrentExperimentRedaction.NormalizeCode(trace.Reason, "none"));
                    writer.WriteNumber("requestId", trace.RequestId);
                    writer.WriteNumber("hashAttemptId", trace.HashAttemptId);
                    writer.WriteNumber("pieceIndex", trace.PieceIndex);
                    writer.WriteNumber("blockIndex", trace.BlockIndex);
                    writer.WriteNumber("peerNumber", trace.PeerNumber);
                    writer.WriteNumber("generation", trace.Generation);
                    WriteNullableInt64(writer, "enqueuedTimestamp", trace.EnqueuedTimestamp);
                    WriteNullableInt64(writer, "sendStartedTimestamp", trace.SendStartedTimestamp);
                    WriteNullableInt64(writer, "sendCompletedTimestamp", trace.SendCompletedTimestamp);
                    writer.WriteNumber("anchorPieceIndex", trace.AnchorPieceIndex);
                    writer.WriteNumber("recoveryPieceIndex", trace.RecoveryPieceIndex);
                    writer.WriteNumber("quietMilliseconds", trace.QuietMilliseconds);
                    writer.WriteNumber("thresholdMilliseconds", trace.ThresholdMilliseconds);
                    writer.WriteNumber("oldestRequestAgeMilliseconds", trace.OldestRequestAgeMilliseconds);
                    writer.WriteNumber("oldestRequestId", trace.OldestRequestId);
                    writer.WriteNumber("oldestBlockIndex", trace.OldestBlockIndex);
                    writer.WriteNumber("oldestCopies", trace.OldestCopies);
                    writer.WriteBoolean("peerOwnsOldest", trace.PeerOwnsOldest);
                    writer.WriteNumber("progressTimestamp", trace.ProgressTimestamp);
                    writer.WriteNumber("queueDepth", trace.QueueDepth);
                    writer.WriteNumber("maxPendingRequests", trace.MaxPendingRequests);
                    writer.WriteNumber("adaptiveRequestLimit", trace.AdaptiveRequestLimit);
                    writer.WriteBoolean("canRequestMore", trace.CanRequestMore);
                    writer.WriteBoolean("hasPiece", trace.HasPiece);
                    writer.WriteBoolean("isChoking", trace.IsChoking);
                    writer.WriteBoolean("supportsFastPeer", trace.SupportsFastPeer);
                    writer.WriteBoolean("allowedFast", trace.AllowedFast);
                    writer.WriteNumber("repeatedHashFails", trace.RepeatedHashFails);
                    writer.WriteNumber("copies", trace.Copies);
                    writer.WriteNumber("peerCooldownMilliseconds", trace.PeerCooldownMilliseconds);
                    writer.WriteNumber("recoveryBudgetRemaining", trace.RecoveryBudgetRemaining);
                    writer.WriteBoolean("isDuplicate", trace.IsDuplicate);
                    if (trace.HashPassed is { } hashPassed)
                        writer.WriteBoolean("hashPassed", hashPassed);
                    else
                        writer.WriteNull("hashPassed");
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            else
                writer.WriteNullValue();
            writer.WriteEndObject();
        }, indented: false);
    }

    private byte[] SerializeLatestSample(DateTimeOffset timestamp, long elapsedMilliseconds,
        TorrentExperimentSampleSnapshot value, bool historyRecorded)
    {
        // Only fixed, numeric observations and fixed codes belong here. Never
        // copy peer endpoints, torrent names, or variable-sized request traces.
        byte[] payload = Serialize(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("schema", "stremio.torrent-experiment.latest.v1");
            writer.WriteString("timestampUtc", timestamp);
            writer.WriteNumber("elapsedMilliseconds", elapsedMilliseconds);
            writer.WriteBoolean("historyRecorded", historyRecorded);
            WriteLatestPublicationFailure(writer);
            writer.WriteString("managerState", TorrentExperimentRedaction.NormalizeCode(value.ManagerState, "unknown"));
            writer.WriteNumber("connectedPeers", value.ConnectedPeers);
            writer.WriteNumber("knownPeers", value.KnownPeers);
            WriteNullableNumber(writer, "dataSendingPeers", value.Cache?.DataSendingPeers);
            WriteNullableNumber(writer, "peerSampleMilliseconds", value.Cache?.PeerSampleMilliseconds);
            WriteObservationTime(writer, "runtimeCapturedAtUtc", value.RuntimeCapturedAtUtc);
            DateTimeOffset? transportObservedAt = TransportObservedAt(value);
            WriteObservationTime(writer, "transportObservedAtUtc", transportObservedAt);
            WriteNullableNumber(writer, "transportSampleAgeMilliseconds",
                AgeAtWrite(timestamp, transportObservedAt, value.Cache?.TransportSampleAgeMilliseconds));
            WritePieceWait(writer, value.Cache?.PieceWait);
            writer.WriteNumber("downloadRateBytesPerSecond", value.DownloadRateBytesPerSecond);
            writer.WriteNumber("downloadedBytes", value.DownloadedBytes);
            WriteNullableInt64(writer, "cacheAllocatedBytes", value.Cache?.CacheAllocatedBytes);
            WriteNullableInt64(writer, "cacheVerifiedBytes", value.Cache?.CacheVerifiedBytes);
            WriteNullableInt64(writer, "cacheLimitBytes", value.Cache?.CacheLimitBytes);
            WriteNullableInt64(writer, "evictedPieces", value.Cache?.EvictedPieces);
            writer.WritePropertyName("playback");
            if (value.Playback is { } playback)
            {
                writer.WriteStartObject();
                writer.WriteString("observedAtUtc", playback.ObservedAtUtc);
                WriteNullableNumber(writer, "observationAgeMilliseconds",
                    AgeAtWrite(timestamp, playback.ObservedAtUtc, value.PlaybackObservationAgeMilliseconds));
                writer.WriteString("state", TorrentExperimentRedaction.NormalizeCode(playback.State, "unknown"));
                WriteNullableNumber(writer, "positionSeconds", playback.PositionSeconds);
                WriteNullableNumber(writer, "rate", playback.PlaybackRate);
                WriteNullableNumber(writer, "reportedBufferedAheadSeconds", playback.ReportedBufferedAheadSeconds);
                WritePlaybackStalls(writer, playback.Stalls);
                WriteObservationTime(writer, "metadataObservedAtUtc", value.PlaybackMetadataObservedAtUtc);
                WriteNullableNumber(writer, "metadataObservationAgeMilliseconds",
                    AgeAtWrite(timestamp, value.PlaybackMetadataObservedAtUtc, value.PlaybackMetadataObservationAgeMilliseconds));
                WriteTimelineTrace(writer, playback.TimelineTrace, 0, 2);
                writer.WritePropertyName("torrentBuffer");
                if (playback.TorrentBuffer is { } buffer)
                {
                    writer.WriteStartObject();
                    writer.WriteString("state", buffer.State);
                    WriteObservationTime(writer, "observedAtUtc", buffer.ObservedAtUtc);
                    writer.WriteBoolean("hasCurrentRead", buffer.HasCurrentRead);
                    writer.WriteNumber("epoch", buffer.Epoch);
                    writer.WriteNumber("readPosition", buffer.ReadPosition);
                    writer.WriteNumber("contiguousBytes", buffer.ContiguousBytes);
                    writer.WriteNumber("targetBytes", buffer.TargetBytes);
                    writer.WriteNumber("activePieceWaitMilliseconds", buffer.ActivePieceWaitMilliseconds);
                    WriteNullableNumber(writer, "totalPieceWaitMilliseconds", buffer.TotalPieceWaitMilliseconds);
                    writer.WriteEndObject();
                }
                else writer.WriteNullValue();
                writer.WriteEndObject();
            }
            else writer.WriteNullValue();
            writer.WritePropertyName("mediaReads");
            if (value.MediaReads is { } reads)
            {
                writer.WriteStartObject();
                writer.WriteNumber("completedReads", reads.CompletedReads);
                writer.WriteNumber("completedBytes", reads.CompletedBytes);
                writer.WriteNumber("maximumReadMilliseconds", reads.MaximumReadMilliseconds);
                writer.WriteNumber("activeReads", reads.ActiveReads);
                WriteNullableNumber(writer, "oldestActiveReadMilliseconds", reads.OldestActiveReadMilliseconds);
                WriteCompletedReadTrace(writer, reads, 0, 2);
                writer.WriteEndObject();
            }
            else writer.WriteNullValue();
            writer.WriteEndObject();
        }, indented: false);
        if (payload.Length > 8 * 1024)
            throw new InvalidOperationException("The latest diagnostic sample exceeded its fixed size limit.");
        return payload;
    }

    private static void WriteTimelineTrace(Utf8JsonWriter writer,
        Stremio.Playback.PlaybackTimelineDiagnosticSnapshot? trace, long afterSequence, int maximumEntries)
    {
        writer.WritePropertyName("timelineTrace");
        if (trace is null || trace.TimestampFrequency <= 0)
        {
            writer.WriteNullValue();
            return;
        }
        var points = trace.Points.Where(point => point.Sequence > afterSequence).TakeLast(maximumEntries).ToArray();
        writer.WriteStartObject();
        writer.WriteString("measurement", "sampled_player_position_not_presented_frames");
        writer.WriteNumber("nominalIntervalMilliseconds", 250);
        writer.WriteNumber("originTimestamp", trace.OriginTimestamp);
        writer.WriteString("originUtc", trace.OriginUtc);
        writer.WriteNumber("timestampFrequency", trace.TimestampFrequency);
        writer.WriteNumber("capturedTimestamp", trace.CapturedTimestamp);
        writer.WriteNumber("afterSequence", afterSequence);
        writer.WriteNumber("earlierEntriesNotIncluded", points.Length == 0 ? 0 : Math.Max(0, points[0].Sequence - afterSequence - 1));
        writer.WriteStartArray("points");
        foreach (var point in points)
        {
            writer.WriteStartObject();
            writer.WriteNumber("sequence", point.Sequence);
            writer.WriteNumber("timestamp", point.Timestamp);
            writer.WriteString("observedAtUtc", point.ObservedAtUtc);
            writer.WriteString("state", TorrentExperimentRedaction.NormalizeCode(point.State, "unknown"));
            writer.WriteNumber("positionSeconds", point.PositionSeconds);
            writer.WriteNumber("rate", point.Rate);
            writer.WriteBoolean("isSeeking", point.IsSeeking);
            writer.WriteNumber("stallCount", point.Stalls.Count);
            writer.WriteNumber("activeStallMilliseconds", point.Stalls.ActiveMilliseconds);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteCompletedReadTrace(Utf8JsonWriter writer,
        Stremio.Playback.MediaReadSnapshot reads, long afterSequence, int maximumEntries)
    {
        writer.WritePropertyName("completedReadTrace");
        if (reads.TraceTimestampFrequency <= 0)
        {
            writer.WriteNullValue();
            return;
        }
        var details = reads.RecentCompletedReads.Where(read => read.Sequence > afterSequence).TakeLast(maximumEntries).ToArray();
        writer.WriteStartObject();
        writer.WriteString("measurementBoundary", "view_post_generation_validation");
        writer.WriteNumber("minimumDurationMilliseconds", Stremio.Playback.MediaReadDiagnostics.SlowReadThresholdMilliseconds);
        writer.WriteNumber("originTimestamp", reads.TraceOriginTimestamp);
        writer.WriteString("originUtc", reads.TraceOriginUtc);
        writer.WriteNumber("timestampFrequency", reads.TraceTimestampFrequency);
        writer.WriteNumber("capturedTimestamp", reads.TraceCapturedTimestamp);
        writer.WriteNumber("afterSequence", afterSequence);
        writer.WriteNumber("earlierEntriesNotIncluded", details.Length == 0 ? 0 : Math.Max(0, details[0].Sequence - afterSequence - 1));
        writer.WriteStartArray("reads");
        foreach (var read in details)
        {
            writer.WriteStartObject();
            writer.WriteNumber("sequence", read.Sequence);
            writer.WriteNumber("readId", read.ReadId);
            writer.WriteNumber("viewId", read.ViewId);
            writer.WriteNumber("generation", read.Generation);
            writer.WriteNumber("position", read.Position);
            writer.WriteNumber("requestedBytes", read.RequestedBytes);
            writer.WriteNumber("returnedBytes", read.ReturnedBytes);
            writer.WriteNumber("startedTimestamp", read.StartedTimestamp);
            WriteNullableInt64(writer, "sourceStartedTimestamp", read.SourceStartedTimestamp);
            writer.WriteNumber("completedTimestamp", read.CompletedTimestamp);
            writer.WriteString("completedAtUtc", reads.TraceOriginUtc + TimeSpan.FromSeconds(
                (read.CompletedTimestamp - reads.TraceOriginTimestamp) / (double)reads.TraceTimestampFrequency));
            writer.WriteNumber("durationMilliseconds", read.DurationMilliseconds);
            writer.WriteString("lastStage", read.Stage);
            writer.WriteString("outcome", read.Outcome);
            writer.WriteBoolean("staleCompletion", read.StaleCompletion);
            WriteNullableUInt64(writer, "firstNativeReadId", read.FirstNativeReadId);
            WriteNullableUInt64(writer, "lastNativeReadId", read.LastNativeReadId);
            writer.WriteNumber("nativeReadCount", read.NativeReadCount);
            WriteNullableInt64(writer, "lastNativePosition", read.LastNativePosition);
            WriteNullableNumber(writer, "lastNativeRequestedBytes", read.LastNativeRequestedBytes);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteNullableUInt64(Utf8JsonWriter writer, string name, ulong? value)
    {
        if (value is { } number) writer.WriteNumber(name, number);
        else writer.WriteNull(name);
    }

    private static void WritePieceWait(Utf8JsonWriter writer, TorrentPieceWaitDiagnostics? wait)
    {
        writer.WritePropertyName("pieceWait");
        if (wait is null)
        {
            writer.WriteNullValue();
            return;
        }
        writer.WriteStartObject();
        WriteNullableNumber(writer, "pieceIndex", wait.PieceIndex);
        WriteNullableNumber(writer, "missingBlocks", wait.MissingBlocks);
        WriteNullableNumber(writer, "requestedBlocks", wait.RequestedBlocks);
        WriteNullableNumber(writer, "writingBlocks", wait.WritingBlocks);
        WriteNullableNumber(writer, "availability", wait.Availability);
        WriteNullableNumber(writer, "oldestObservedRequestMilliseconds", wait.OldestObservedRequestMilliseconds);
        WriteNullableNumber(writer, "deadlineAgeMilliseconds", wait.DeadlineAgeMilliseconds);
        WriteNullableNumber(writer, "deadlineOverdueMilliseconds", wait.DeadlineOverdueMilliseconds);
        WriteNullableNumber(writer, "activeWaitMilliseconds", wait.ActiveWaitMilliseconds);
        writer.WriteEndObject();
    }

    private static void WritePlaybackStalls(Utf8JsonWriter writer, Stremio.Diagnostics.PlaybackStallSnapshot? stalls)
    {
        writer.WritePropertyName("stalls");
        if (stalls is null)
        {
            writer.WriteNullValue();
            return;
        }
        writer.WriteStartObject();
        writer.WriteString("measurement", "sampled_no_timeline_progress");
        writer.WriteNumber("thresholdMilliseconds", Stremio.Diagnostics.PlaybackStallDiagnostics.ThresholdMilliseconds);
        writer.WriteNumber("count", stalls.Count);
        writer.WriteNumber("totalMilliseconds", stalls.TotalMilliseconds);
        writer.WriteNumber("longestMilliseconds", stalls.LongestMilliseconds);
        writer.WriteNumber("activeMilliseconds", stalls.ActiveMilliseconds);
        writer.WriteNumber("observedPlayingMilliseconds", stalls.ObservedPlayingMilliseconds);
        writer.WriteNumber("advancedSeconds", stalls.AdvancedSeconds);
        writer.WriteNumber("discardedSampleGaps", stalls.DiscardedSampleGaps);
        writer.WriteEndObject();
    }

    private static void WriteNullableNumber(Utf8JsonWriter writer, string name, double? value)
    {
        if (value.HasValue && double.IsFinite(value.Value))
            writer.WriteNumber(name, value.Value);
        else
            writer.WriteNull(name);
    }

    private static void WriteNullableInt64(Utf8JsonWriter writer, string name, long? value)
    {
        if (value.HasValue)
            writer.WriteNumber(name, value.Value);
        else
            writer.WriteNull(name);
    }

    private byte[] SerializeSummary(
        TorrentExperimentRunContext context,
        TorrentExperimentRunSummary value)
    {
        return Serialize(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("schema", "stremio.torrent-experiment.summary.v1");
            writer.WriteString("runId", context.RunId);
            writer.WriteString("preset", context.Preset.ToString());
            writer.WriteString("runMode", context.RunMode.ToString());
            writer.WriteString("sourceFingerprint", context.SourceFingerprint);
            writer.WriteString("completedAtUtc", value.CompletedAtUtc);
            writer.WriteString("outcome", value.Completion.Outcome.ToString());
            writer.WriteString("outcomeCode", value.Completion.OutcomeCode);
            writer.WriteNumber("elapsedMilliseconds", value.ElapsedMilliseconds);
            WriteOptionalNumber(writer, "metadataMilliseconds", value.Completion.MetadataMilliseconds);
            WriteOptionalNumber(writer, "playbackOpenMilliseconds", value.Completion.PlaybackOpenMilliseconds);
            WriteOptionalNumber(writer, "firstReadMilliseconds", value.Completion.FirstReadMilliseconds);
            WriteOptionalNumber(writer, "firstProgressMilliseconds", value.Completion.FirstProgressMilliseconds);
            WriteOptionalNumber(writer, "seekMilliseconds", value.Completion.SeekMilliseconds);
            writer.WriteNumber("bytesRead", value.Completion.BytesRead);
            writer.WriteNumber("seekBytesRead", value.Completion.SeekBytesRead);
            writer.WriteNumber("eventCount", value.EventCount);
            writer.WriteNumber("sampleCount", value.SampleCount);
            WriteLatestPublicationFailure(writer);
            writer.WriteNumber("downloadRateP50", value.DownloadRateP50);
            writer.WriteNumber("downloadRateP95", value.DownloadRateP95);
            writer.WriteNumber("peakDownloadRate", value.PeakDownloadRate);
            writer.WriteNumber("peakConnectedPeers", value.PeakConnectedPeers);
            writer.WriteNumber("peakKnownPeers", value.PeakKnownPeers);
            writer.WriteNumber("finalDownloadedBytes", value.FinalDownloadedBytes);
            WriteOptionalNumber(writer, "finalUploadedBytes", value.FinalUploadedBytes);
            WriteOptionalNumber(writer, "finalP2PDownloadedBytes", value.FinalP2PDownloadedBytes);
            WriteOptionalNumber(writer, "finalWebSeedDownloadedBytes", value.FinalWebSeedDownloadedBytes);
            writer.WriteEndObject();
        }, indented: true);
    }

    private static void WriteOptionalNumber(Utf8JsonWriter writer, string name, long? value)
    {
        if (value.HasValue)
            writer.WriteNumber(name, value.Value);
        else
            writer.WriteNull(name);
    }

    private static byte[] Serialize(Action<Utf8JsonWriter> write, bool indented)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = indented }))
        {
            write(writer);
            writer.Flush();
        }
        return buffer.WrittenSpan.ToArray();
    }
}

public sealed class TorrentExperimentSampler : IAsyncDisposable
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(1);
    private readonly TorrentExperimentArtifactWriter writer;
    private readonly Func<CancellationToken, ValueTask<TorrentExperimentSampleSnapshot>> capture;
    private readonly TimeProvider timeProvider;
    private readonly CancellationTokenSource cancellation = new();
    private Task? loop;
    private bool disposed;

    public TorrentExperimentSampler(
        TorrentExperimentArtifactWriter writer,
        Func<CancellationToken, ValueTask<TorrentExperimentSampleSnapshot>> capture,
        TimeSpan? interval = null,
        TimeProvider? timeProvider = null)
    {
        this.writer = writer ?? throw new ArgumentNullException(nameof(writer));
        this.capture = capture ?? throw new ArgumentNullException(nameof(capture));
        this.timeProvider = timeProvider ?? TimeProvider.System;
        Interval = interval ?? DefaultInterval;
        if (Interval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(interval));
    }

    public TimeSpan Interval { get; }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (loop is not null)
            throw new InvalidOperationException("The sampler has already started.");
        loop = RunAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed)
            return;
        disposed = true;
        cancellation.Cancel();
        if (loop is not null)
            await loop.ConfigureAwait(false);
        cancellation.Dispose();
    }

    private async Task RunAsync()
    {
        try
        {
            await writer.RecordSampleAsync(
                await capture(cancellation.Token).ConfigureAwait(false),
                cancellation.Token).ConfigureAwait(false);
            using var timer = new PeriodicTimer(Interval, timeProvider);
            while (await timer.WaitForNextTickAsync(cancellation.Token).ConfigureAwait(false))
            {
                await writer.RecordSampleAsync(
                    await capture(cancellation.Token).ConfigureAwait(false),
                    cancellation.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            try
            {
                await writer.RecordEventAsync(
                    TorrentExperimentEventKind.SamplingFailed,
                    error.GetType().Name, cancellationToken: cancellation.Token).ConfigureAwait(false);
            }
            catch
            {
                // Telemetry is best-effort and must never fail playback or the probe itself.
            }
        }
    }
}

internal static class TorrentExperimentRedaction
{
    public static string Fingerprint(string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value.Trim());
        byte[] hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash.AsSpan(0, 12)).ToLowerInvariant();
    }

    public static string Fingerprint(string value, string runSalt)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(runSalt);
        return Fingerprint(runSalt + "\n" + value);
    }

    public static string NormalizeCode(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;

        string input = value.Trim();
        if (LooksSensitive(input))
            return "redacted_" + Fingerprint(input);

        var builder = new StringBuilder(Math.Min(input.Length, 64));
        for (int index = 0; index < input.Length && builder.Length < 64; index++)
        {
            char character = input[index];
            if ((character >= 'a' && character <= 'z') ||
                (character >= 'A' && character <= 'Z') ||
                (character >= '0' && character <= '9') ||
                character is '.' or '-' or '_')
            {
                builder.Append(character);
            }
            else
            {
                builder.Append('_');
            }
        }

        return builder.Length == 0 ? fallback : builder.ToString();
    }

    private static bool LooksSensitive(string value)
    {
        return value.Contains("magnet:", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("://", StringComparison.Ordinal) ||
               value.IndexOfAny(['\\', '/', '@', '?', '&', '=']) >= 0 ||
               IPAddress.TryParse(value, out _);
    }
}
