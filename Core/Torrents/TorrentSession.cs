using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Storage;
using Stremio.Playback;

namespace Stremio.Torrents;

public sealed class TorrentSession : IAsyncDisposable
{
    private static readonly TorrentMetadataMemoryCache SharedMetadataCache = new();
    private readonly TorrentMetadataMemoryCache MetadataCache;
    private readonly TorrentMetadataDiskCache? diskMetadataCache;
    private readonly ITorrentMetadataDownloader? metadataDownloader;
    private readonly IExactSourceMetadataDownloader? exactSourceMetadataDownloader;
    private readonly Func<NativeTorrentConfiguration, INativeTorrentEngine> nativeFactory;
    private readonly RingCacheOptions cacheOptions;
    private readonly TorrentExperimentOptions experimentOptions;
    private readonly string sessionDirectory;
    private readonly string? diagnosticsDirectory;
    private readonly MetadataDiscoveryTrace metadataDiscovery = new();
    private readonly object runtimeSnapshotGate = new();
    private readonly SemaphoreSlim streamingGate = new(1, 1);
    private readonly SemaphoreSlim metadataGate = new(1, 1);
    private readonly TimeSpan metadataDrainTimeout;
    private readonly TimeProvider metadataDiscoveryClock;
    private TorrentDescriptor? torrent;
    private INativeTorrentEngine? nativeEngine;
    private Task<INativeTorrentEngine>? pendingNativeCreation;
    private TorrentRuntimeSnapshot? lastRuntimeSnapshot;
    private NativeTorrentStream? activeStream;
    private string[] playbackTrackers = [];
    private CancellationTokenSource? pendingMetadataCancellation;
    private Task? pendingMetadataCompletion;
    private long metadataOperationGeneration;
    private bool disposeStarted, disposed;
    private TorrentSessionLifecycleState lifecycleState;
    private TorrentExperimentArtifactWriter? telemetryWriter;
    private TorrentSourceIdentityEvidence? telemetrySourceIdentity;
    private TorrentExperimentSampler? telemetrySampler;
    private long? telemetryMetadataMilliseconds, telemetryPlaybackOpenMilliseconds;
    private long telemetryRunStartedTimestamp;
    private long? telemetryFirstProgressMilliseconds, telemetryFirstReadMilliseconds;
    private int telemetryFirstPeerRecorded;
    private long telemetrySeekId;
    private (TorrentExperimentOutcome Outcome, string Code)? telemetryStartupFailure;
    private long? telemetrySeekStartedMilliseconds, telemetrySeekMilliseconds;
    private long telemetrySeekStartBytes, telemetryBytesRead, telemetrySeekBytesRead;
    private bool telemetryFirstPayloadRecorded;
    private long telemetryReportedEvictionCount;
    private PlaybackDiagnosticObservation? playbackObservation;
    private PlaybackTimelineDiagnostics? playbackTimelineDiagnostics;
    private long playbackObservationTimestamp;
    private MediaReadDiagnostics? mediaReadDiagnostics;

    public TorrentSession(
        string cacheDirectory,
        string engineStateDirectory,
        string diagnosticsDirectory,
        RingCacheOptions cacheOptions,
        TorrentPerformanceProfile performanceProfile,
        string? metadataCacheDirectory = null)
        : this(
            cacheDirectory,
            null,
            cacheOptions,
            new HttpExactSourceMetadataDownloader(),
            performanceProfile,
            engineStateDirectory,
            diagnosticsDirectory,
            metadataCacheDirectory: metadataCacheDirectory)
    {
    }

    internal TorrentSession(
        string cacheDirectory,
        ITorrentMetadataDownloader? metadataDownloader,
        RingCacheOptions? cacheOptions = null,
        IExactSourceMetadataDownloader? exactSourceMetadataDownloader = null,
        TorrentPerformanceProfile performanceProfile = TorrentPerformanceProfile.Default,
        string? engineStateDirectory = null,
        string? diagnosticsDirectory = null,
        TimeSpan? metadataDrainTimeout = null,
        string? metadataCacheDirectory = null,
        TorrentMetadataMemoryCache? memoryMetadataCache = null,
        Func<NativeTorrentConfiguration, INativeTorrentEngine>? nativeFactory = null,
        TimeProvider? metadataDiscoveryClock = null)
    {
        MetadataCache = memoryMetadataCache ?? SharedMetadataCache;
        diskMetadataCache = metadataCacheDirectory is null ? null : new TorrentMetadataDiskCache(metadataCacheDirectory);
        cacheOptions ??= RingCacheOptions.XboxPrototype;
        sessionDirectory = cacheDirectory;
        this.diagnosticsDirectory = diagnosticsDirectory;
        this.metadataDrainTimeout = metadataDrainTimeout ?? TimeSpan.FromSeconds(5);
        if (this.metadataDrainTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(metadataDrainTimeout));
        this.cacheOptions = cacheOptions;
        experimentOptions = TorrentExperimentBuildSelection.Resolve(performanceProfile);
        EngineSettings = TorrentEngineConfiguration.CreateEngineSettings(
            engineStateDirectory ?? Path.Combine(cacheDirectory, "TorrentEngineState"), 4L * 1024 * 1024, experimentOptions);
        this.metadataDownloader = metadataDownloader;
        this.exactSourceMetadataDownloader = exactSourceMetadataDownloader;
        this.nativeFactory = nativeFactory ?? (configuration => new NativeTorrentEngine(configuration));
        this.metadataDiscoveryClock = metadataDiscoveryClock ?? TimeProvider.System;
    }

    public TorrentEngineSettings EngineSettings { get; }
    public bool HasMetadata => torrent is not null;
    public bool IsStreaming => nativeEngine is not null && activeStream is not null;
    public TorrentSessionLifecycleState LifecycleState { get { lock (runtimeSnapshotGate) return lifecycleState; } }
    public bool IsCacheExhausted => NativeStatusError().Contains("cache_exhausted", StringComparison.Ordinal);
    public string MetadataDiscoveryReport => metadataDiscovery.Format();
    public TorrentRuntimeSnapshot? LastStartupFailureSnapshot { get; private set; }
    private string NativeStatusError()
    {
        try { using var status = nativeEngine?.Status(); return status?.RootElement.GetProperty("error").GetString() ?? ""; }
        catch (ObjectDisposedException) { return ""; }
    }
    public TorrentRuntimeSnapshot GetRuntimeSnapshot()
    {
        INativeTorrentEngine? current;
        lock (runtimeSnapshotGate)
        {
            current = nativeEngine;
            if (current is null && lastRuntimeSnapshot is not null)
                return InactiveRuntimeSnapshot(lastRuntimeSnapshot);
        }
        try
        {
            using var status = current?.Status();
            JsonElement data = status?.RootElement ?? default;
            var snapshot = ParseRuntimeSnapshot(data, telemetryBytesRead, cacheOptions.PayloadBytes);
            lock (runtimeSnapshotGate) if (ReferenceEquals(nativeEngine,current)) lastRuntimeSnapshot = snapshot;
            return snapshot;
        }
        catch (ObjectDisposedException)
        { lock (runtimeSnapshotGate) return lastRuntimeSnapshot is { } previous
                ? InactiveRuntimeSnapshot(previous)
                : new TorrentRuntimeSnapshot(0, telemetryBytesRead, 0, 0, 0, 0, cacheOptions.PayloadBytes, 0); }
    }
    internal static TorrentRuntimeSnapshot InactiveRuntimeSnapshot(TorrentRuntimeSnapshot snapshot) => snapshot with
    {
        DownloadBytesPerSecond = 0, ConnectedPeers = 0, KnownPeers = 0, CacheBytes = 0, PinnedPieces = 0,
        CacheAllocatedBytes = null, CacheVerifiedBytes = null, DataSendingPeers = null, PieceWait = null,
        PeerSampleMilliseconds = null, TransportSampleAgeMilliseconds = null,
    };
    internal static TorrentRuntimeSnapshot ParseRuntimeSnapshot(JsonElement data, long fallbackDownloadedBytes, long cacheLimitBytes) =>
            new TorrentRuntimeSnapshot(Number(data,"downloadRate"), Number(data,"downloadedBytes",fallbackDownloadedBytes),
                (int)Number(data,"connectedPeers"), (int)Number(data,"knownPeers"), Decimal(data,"progress"),
                Number(data,"cacheBytes"), Number(data,"cacheLimitBytes", cacheLimitBytes),
                Number(data,"evictedPieces"), Number(data,"redownloadedPieces"), Number(data,"rejectedStaleMediaReads"),
                Number(data,"rejectedStalePeerUploads"), (int)Number(data,"pinnedPieces"))
            {
                EvictedBytes = Number(data,"evictedBytes"), VerifiedRedownloadedBytes = Number(data,"verifiedRedownloadedBytes"),
                CacheAllocatedBytes = NonnegativeNumber(data, "cacheAllocatedBytes"),
                CacheVerifiedBytes = NonnegativeNumber(data, "cacheVerifiedBytes"),
                DataSendingPeers = OptionalCount(data, "dataSendingPeers"),
                PeerSampleMilliseconds = OptionalMilliseconds(data, "peerSampleMilliseconds"),
                TransportSampleAgeMilliseconds = OptionalMilliseconds(data, "transportSampleAgeMilliseconds"),
                PieceWait = ParsePieceWait(data),
            };
    internal static TorrentPieceWaitDiagnostics? ParsePieceWait(JsonElement data) =>
        OptionalCount(data, "waitingPieceIndex") is { } piece ? new(
            piece, OptionalCount(data, "waitingPieceMissingBlocks"), OptionalCount(data, "waitingPieceRequestedBlocks"),
            OptionalCount(data, "waitingPieceWritingBlocks"), OptionalCount(data, "waitingPieceAvailability"),
            OptionalMilliseconds(data, "waitingPieceOldestObservedRequestMilliseconds"),
            OptionalMilliseconds(data, "waitingPieceDeadlineAgeMilliseconds"),
            OptionalMilliseconds(data, "waitingPieceDeadlineOverdueMilliseconds"),
            OptionalMilliseconds(data, "pieceWaitMilliseconds")) : null;
    private static long? NonnegativeNumber(JsonElement data, string name) =>
        OptionalNumber(data, name) is { } number && number >= 0 ? number : null;
    private static int? OptionalCount(JsonElement data, string name) =>
        NonnegativeNumber(data, name) is { } number && number <= int.MaxValue ? (int)number : null;
    private static double? OptionalMilliseconds(JsonElement data, string name) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var result) &&
        result.ValueKind == JsonValueKind.Number && result.TryGetDouble(out double number) &&
        double.IsFinite(number) && number >= 0 ? number : null;
    private static long Number(JsonElement value, string name, long fallback = 0) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var result) && result.TryGetInt64(out long number) ? number : fallback;
    private static double Decimal(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var result) && result.TryGetDouble(out double number) ? number : 0;
    private static long? OptionalNumber(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var result) && result.ValueKind == JsonValueKind.Number && result.TryGetInt64(out long number) ? number : null;

    public void UpdatePlaybackDiagnostics(
        PlaybackDiagnosticObservation? observation,
        MediaReadDiagnostics? reads,
        PlaybackTimelineDiagnostics? timeline = null)
    {
        lock (runtimeSnapshotGate)
        {
            playbackObservation = observation;
            playbackObservationTimestamp = Stopwatch.GetTimestamp();
            mediaReadDiagnostics = reads;
            playbackTimelineDiagnostics = timeline;
        }
    }

    public void NotifyMediaOpened()
    {
        _ = RecordTelemetryEventAsync(
            TorrentExperimentEventKind.MediaOpened,
            value: TelemetryElapsedMilliseconds());
    }

    public void NotifyPositivePlaybackProgress()
    {
        long? elapsed = null;
        lock (runtimeSnapshotGate)
        {
            if (telemetryFirstProgressMilliseconds is null)
            {
                telemetryFirstProgressMilliseconds = TelemetryElapsedMilliseconds();
                elapsed = telemetryFirstProgressMilliseconds;
            }
        }

        if (elapsed.HasValue)
        {
            _ = RecordTelemetryEventAsync(
                TorrentExperimentEventKind.FirstProgress,
                value: elapsed.Value);
        }
    }

    public void NotifyResumeRequested(TimeSpan position)
    {
        telemetrySourceIdentity?.RecordResume(position);
        _ = RecordTelemetryEventAsync(TorrentExperimentEventKind.ResumeRequested,
            value: Math.Max(0, (long)position.TotalMilliseconds));
    }

    public void NotifyNativePlaybackStartupFailure(bool timedOut)
        => NotifyPlaybackStartupFailure(
            timedOut ? TorrentExperimentOutcome.TimedOut : TorrentExperimentOutcome.Failed,
            timedOut ? "native_startup_timeout" : "native_startup_failed");

    private void NotifyPlaybackStartupFailure(TorrentExperimentOutcome outcome, string code)
    {
        lock (runtimeSnapshotGate)
        {
            if (telemetryWriter is null || telemetryStartupFailure is not null ||
                telemetryFirstProgressMilliseconds.HasValue)
                return;
            // Stop/Dispose is cleanup after this failure, not a successful run.
            telemetryStartupFailure = (outcome, code);
        }
        _ = RecordTelemetryEventAsync(TorrentExperimentEventKind.PlaybackStartupFailed,
            code, TelemetryElapsedMilliseconds());
    }

    public void NotifySeekStarted(TimeSpan? targetPosition = null, bool initialResume = false)
    {
        long elapsed = TelemetryElapsedMilliseconds();
        long seekId;
        lock (runtimeSnapshotGate)
        {
            seekId = ++telemetrySeekId;
            telemetrySeekStartedMilliseconds = elapsed;
            telemetrySeekStartBytes =
                GetRuntimeSnapshot().SessionDownloadedBytes;
        }
        _ = RecordTelemetryEventAsync(
            TorrentExperimentEventKind.SeekStarted,
            code: $"seek_{seekId}",
            value: elapsed);
        if (targetPosition.HasValue)
            _ = RecordTelemetryEventAsync(TorrentExperimentEventKind.SeekTargetRequested,
                code: initialResume ? $"initial_resume_{seekId}" : $"seek_{seekId}",
                value: Math.Max(0, (long)targetPosition.Value.TotalMilliseconds));
    }

    public void NotifySeekCompleted()
    {
        long duration;
        long seekId;
        lock (runtimeSnapshotGate)
        {
            if (telemetrySeekStartedMilliseconds is null)
                return;
            duration = Math.Max(
                0,
                TelemetryElapsedMilliseconds() - telemetrySeekStartedMilliseconds.Value);
            telemetrySeekMilliseconds = duration;
            seekId = telemetrySeekId;
            long currentBytes =
                GetRuntimeSnapshot().SessionDownloadedBytes;
            telemetrySeekBytesRead = Math.Max(0, currentBytes - telemetrySeekStartBytes);
            telemetrySeekStartedMilliseconds = null;
        }
        _ = RecordTelemetryEventAsync(
            TorrentExperimentEventKind.SeekCompleted,
            code: $"seek_{seekId}",
            value: duration);
    }

    public void NotifyStallStarted()
    {
        lock (runtimeSnapshotGate)
        {
            if (telemetryFirstProgressMilliseconds is null)
                return;
        }
        _ = RecordTelemetryEventAsync(TorrentExperimentEventKind.StallStarted);
    }

    public void NotifyStallEnded()
    {
        lock (runtimeSnapshotGate)
        {
            if (telemetryFirstProgressMilliseconds is null)
                return;
        }
        _ = RecordTelemetryEventAsync(TorrentExperimentEventKind.StallEnded);
    }

    public async Task<TorrentMetadataResult> ResolveMetadataAsync(
        string magnetUri,
        CancellationToken cancellationToken)
    {
        MagnetValidationResult validation = MagnetInputValidator.Validate(magnetUri);
        if (!validation.IsValid || validation.Magnet is null)
        {
            throw new TorrentSessionException(
                TorrentSessionError.InvalidMagnet,
                validation.Message);
        }

        await metadataGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        CancellationTokenSource? operationCancellation = null;
        TaskCompletionSource? operationCompletion = null;
        long operationGeneration = 0;
        try
        {
            await streamingGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(disposed || disposeStarted, this);
                if (LifecycleState is TorrentSessionLifecycleState.Streaming or
                    TorrentSessionLifecycleState.Cleaning)
                {
                    throw new TorrentSessionException(
                        TorrentSessionError.StreamingUnavailable,
                        "Etkin torrent oynatması veya temizliği tamamlanmadan yeni metadata çözümlemesi başlatılamaz.");
                }

                operationCancellation =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                operationCompletion = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                lock (runtimeSnapshotGate)
                {
                    operationGeneration = ++metadataOperationGeneration;
                    pendingMetadataCancellation = operationCancellation;
                    pendingMetadataCompletion = operationCompletion.Task;
                    torrent = null;
                    SetLifecycleStateLocked(TorrentSessionLifecycleState.MetadataPending);
                }
            }
            finally
            {
                streamingGate.Release();
            }

            return await ResolveMetadataOperationAsync(
                magnetUri,
                validation.Magnet,
                operationGeneration,
                operationCancellation.Token).ConfigureAwait(false);
        }
        finally
        {
            if (operationCompletion is not null)
            {
                lock (runtimeSnapshotGate)
                {
                    if (metadataOperationGeneration == operationGeneration)
                    {
                        pendingMetadataCancellation = null;
                        pendingMetadataCompletion = null;
                    }
                }
                operationCompletion.TrySetResult();
            }
            operationCancellation?.Dispose();
            metadataGate.Release();
        }
    }

    private async Task<TorrentMetadataResult> ResolveMetadataOperationAsync(string playbackMagnetUri,
        MagnetDescriptor validatedMagnet, long generation, CancellationToken token)
    {
        try
        {
            await StartTelemetryRunAsync(playbackMagnetUri, validatedMagnet.InfoHashes, token).ConfigureAwait(false);
            await RecordTelemetryEventAsync(TorrentExperimentEventKind.MetadataStarted).ConfigureAwait(false);
            playbackTrackers = TorrentTrackerList.Distinct(validatedMagnet.AnnounceUrls.Where(IsSupportedTracker), int.MaxValue);
            var discovery = new MagnetDescriptor(validatedMagnet.InfoHashes, validatedMagnet.Name,
                playbackTrackers.Take(TorrentMetadataTrackerAdmission.InitialCount), validatedMagnet.Webseeds, validatedMagnet.Size,
                peerEndpoints: validatedMagnet.PeerEndpoints);
            metadataDiscovery.Begin(validatedMagnet.AnnounceUrls.Count, playbackTrackers.Length);
            TorrentDescriptor resolved;
            if (metadataDownloader is not null)
            {
                ReadOnlyMemory<byte>? exact = await TryDownloadExactMetadataAsync(playbackMagnetUri,
                    validatedMagnet.InfoHashes, token, token).ConfigureAwait(false);
                ReadOnlyMemory<byte> bytes = exact ?? await metadataDownloader.DownloadMetadataAsync(discovery, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                resolved = LoadMatching(bytes, validatedMagnet.InfoHashes);
                metadataDiscovery.Complete(exact is null ? "Peer ut_metadata" : "HTTPS xs exact source");
            }
            else
                resolved = await ResolveNativeMetadataAsync(discovery, playbackMagnetUri, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (resolved.PieceLength > cacheOptions.PayloadBytes || resolved.PieceLength < 16 * 1024 || resolved.PieceLength % (16 * 1024) != 0)
                throw new TorrentSessionException(TorrentSessionError.UnsupportedTorrent,
                    "Torrent parça boyutu ayrılan payload önbelleğiyle güvenli biçimde eşlenemiyor.");
            await streamingGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                lock (runtimeSnapshotGate)
                {
                    if (metadataOperationGeneration != generation || disposeStarted) throw new OperationCanceledException(token);
                    torrent = resolved;
                    SetLifecycleStateLocked(TorrentSessionLifecycleState.MetadataReady);
                }
            }
            finally { streamingGate.Release(); }
            telemetryMetadataMilliseconds = TelemetryElapsedMilliseconds();
            telemetrySourceIdentity?.RecordResolved(resolved);
            await RecordTelemetryEventAsync(TorrentExperimentEventKind.MetadataResolved, value: telemetryMetadataMilliseconds).ConfigureAwait(false);
            return new TorrentMetadataResult(resolved.Name, resolved.Files.Where(file => !file.IsPad)
                .Select(file => new TorrentFileItem(file.Path, file.Length, file.Index)).ToArray());
        }
        catch (Exception error)
        {
            if (error is OperationCanceledException) metadataDiscovery.Cancel(); else metadataDiscovery.Fail(error.Message);
            // A late, non-cooperative injected downloader cannot tear down a newer operation.
            if (generation == metadataOperationGeneration)
            {
                await CloseNativeAsync().ConfigureAwait(false);
                TrySetMetadataOperationIdle(generation);
                await CompleteTelemetryRunAsync(error is OperationCanceledException ? TorrentExperimentOutcome.Canceled : TorrentExperimentOutcome.Failed,
                    error is OperationCanceledException ? "metadata_canceled" : "metadata_error").ConfigureAwait(false);
            }
            if (error is FormatException or ArgumentException or InvalidDataException)
                throw new TorrentSessionException(TorrentSessionError.MetadataUnavailable, "Torrent metadata bilgisi indirilemedi veya geçersiz.", error);
            throw;
        }
    }
    private static bool IsSupportedTracker(string tracker) => Uri.TryCreate(tracker, UriKind.Absolute, out Uri? uri) && uri.Scheme is "http" or "https" or "udp";
    private static TorrentDescriptor LoadMatching(ReadOnlyMemory<byte> bytes, InfoHashes expected)
    {
        TorrentDescriptor result = TorrentDescriptor.Load(bytes.Span);
        if (!result.InfoHashes.Matches(expected)) throw new InvalidDataException("Torrent metadata does not match every requested info hash.");
        return result;
    }
    private static TorrentDescriptor? TryLoadMatchingExactMetadata(ReadOnlyMemory<byte> bytes, InfoHashes expected)
    {
        try { return LoadMatching(bytes, expected); }
        catch (Exception error) when (error is FormatException or ArgumentException or InvalidDataException) { return null; }
    }
    private async Task<TorrentDescriptor> ResolveNativeMetadataAsync(MagnetDescriptor magnet, string sourceUri, CancellationToken token)
    {
        await CloseNativeAsync().ConfigureAwait(false);
        if (MetadataCache.TryGet(magnet.InfoHashes, out var cached) && TryLoadMatchingExactMetadata(cached, magnet.InfoHashes) is { } memory)
        {
            metadataDiscovery.Complete("Process memory metadata cache");
            await RecordTelemetryEventAsync(TorrentExperimentEventKind.MetadataCache,"memory_hit").ConfigureAwait(false);
            return await OpenNativeMetadataAsync(memory, token).ConfigureAwait(false);
        }
        if (diskMetadataCache is not null && await diskMetadataCache.TryReadAsync(magnet.InfoHashes,token).ConfigureAwait(false) is { } persisted &&
            TryLoadMatchingExactMetadata(persisted, magnet.InfoHashes) is { } disk)
        {
            MetadataCache.TryAdd(magnet.InfoHashes,persisted);
            metadataDiscovery.Complete("Persistent metadata cache");
            await RecordTelemetryEventAsync(TorrentExperimentEventKind.MetadataCache,"disk_hit").ConfigureAwait(false);
            return await OpenNativeMetadataAsync(disk, token).ConfigureAwait(false);
        }
        await RecordTelemetryEventAsync(TorrentExperimentEventKind.MetadataCache,"miss").ConfigureAwait(false);
        INativeTorrentEngine created = await CreateNativeEngineAsync(Configuration(magnet.OriginalUri,"magnet",true,magnet.AnnounceUrls.ToArray()), token).ConfigureAwait(false);
        using var race = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<TorrentDescriptor> peer = WaitNativeMetadataAsync(created,magnet.InfoHashes,race.Token, admitSuppliedTrackers: true);
        Task<ReadOnlyMemory<byte>?> exact = TryDownloadExactMetadataAsync(sourceUri,magnet.InfoHashes,race.Token,token);
        // Observe either loser even if caller cancellation exits the whole race.
        _ = peer.ContinueWith(task => _ = task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        _ = exact.ContinueWith(task => _ = task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        await Task.WhenAny(peer,exact).ConfigureAwait(false);
        TorrentDescriptor result;
        // A failed peer attempt is not a winning source. Give the authorized
        // exact source its bounded opportunity before propagating peer failure.
        if (!peer.IsCompletedSuccessfully && await exact.ConfigureAwait(false) is { } bytes)
        {
            race.Cancel();
            try { await peer.ConfigureAwait(false); }
            catch (Exception) when (!token.IsCancellationRequested) { }
            token.ThrowIfCancellationRequested();
            await CloseNativeAsync().ConfigureAwait(false);
            result = LoadMatching(bytes,magnet.InfoHashes);
            result = await OpenNativeMetadataAsync(result, token).ConfigureAwait(false);
            metadataDiscovery.Complete("HTTPS xs exact source");
        }
        else
        {
            result = await peer.ConfigureAwait(false);
            race.Cancel();
            metadataDiscovery.Complete("Peer ut_metadata");
        }
        token.ThrowIfCancellationRequested();
        MetadataCache.TryAdd(magnet.InfoHashes,result.RawBytes);
        if (diskMetadataCache is not null) await diskMetadataCache.TryWriteAsync(magnet.InfoHashes,result.RawBytes,token).ConfigureAwait(false);
        return result;
    }
    private NativeTorrentConfiguration Configuration(string source, string kind, bool metadataOnly, string[] trackers) =>
        new(source, kind, sessionDirectory, Path.Combine(sessionDirectory,"native-" + Guid.NewGuid().ToString("N")), cacheOptions.PayloadBytes, cacheOptions.AuxiliaryBytes, trackers, metadataOnly)
        { Settings = EngineSettings, DiagnosticsDirectory = telemetryWriter?.RunDirectory, DiagnosticsRootDirectory=diagnosticsDirectory };
    private async Task<TorrentDescriptor> OpenNativeMetadataAsync(TorrentDescriptor metadata, CancellationToken token)
    {
        Directory.CreateDirectory(sessionDirectory);
        string path = Path.Combine(sessionDirectory,"session.torrent");
        await File.WriteAllBytesAsync(path,metadata.RawBytes.ToArray(),token).ConfigureAwait(false);
        INativeTorrentEngine created = await CreateNativeEngineAsync(Configuration(path,"torrent",true,metadata.IsPrivate ? [] : playbackTrackers),token).ConfigureAwait(false);
        return await WaitNativeMetadataAsync(created,metadata.InfoHashes,token).ConfigureAwait(false);
    }
    private async Task<INativeTorrentEngine> CreateNativeEngineAsync(NativeTorrentConfiguration configuration,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Task<INativeTorrentEngine> creation;
        lock (runtimeSnapshotGate)
        {
            ObjectDisposedException.ThrowIf(disposed || disposeStarted,this);
            if (pendingNativeCreation is not null || nativeEngine is not null) throw new InvalidOperationException("A native engine is already owned.");
            pendingNativeCreation = creation = Task.Run(() => nativeFactory(configuration));
        }
        INativeTorrentEngine? created = null;
        try
        {
            created = await creation.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            lock (runtimeSnapshotGate)
            {
                if (disposed || disposeStarted || lifecycleState == TorrentSessionLifecycleState.Cleaning)
                    throw new OperationCanceledException(token);
                nativeEngine = created;
                lastRuntimeSnapshot = null;
            }
            return created;
        }
        catch
        {
            if (created is not null)
            {
                // Keep ownership visible to Stop/Dispose until late creation is actually closed.
                lock (runtimeSnapshotGate) nativeEngine = created;
                await CloseNativeAsync().ConfigureAwait(false);
            }
            throw;
        }
        finally { lock (runtimeSnapshotGate) if (ReferenceEquals(pendingNativeCreation,creation)) pendingNativeCreation = null; }
    }
    private async Task<TorrentDescriptor> WaitNativeMetadataAsync(INativeTorrentEngine current, InfoHashes expected, CancellationToken token,
        bool admitSuppliedTrackers = false)
    {
        // Cached metainfo already owns its native source list, including private
        // announce tiers. Only an unresolved magnet needs later supplied batches.
        var trackerAdmission = new TorrentMetadataTrackerAdmission(admitSuppliedTrackers ? playbackTrackers : [], metadataDiscoveryClock);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            using JsonDocument metadata = current.Metadata();
            if (metadata.RootElement.TryGetProperty("ready",out var ready) && ready.GetBoolean())
                return LoadMatching(current.TorrentBlob(),expected).ValidateNativeMetadata(metadata.RootElement);
            using JsonDocument status = current.Status();
            if (status.RootElement.TryGetProperty("error",out var error) && !string.IsNullOrEmpty(error.GetString()))
            {
                string? code = status.RootElement.TryGetProperty("errorCode",out var nativeCode) ? nativeCode.GetString() : null;
                if (code == "unsupported_piece") throw new TorrentSessionException(TorrentSessionError.UnsupportedTorrent,error.GetString()!);
                if (code == "cache_exhausted") throw new TorrentSessionException(TorrentSessionError.CacheExhausted,error.GetString()!);
                throw new IOException(error.GetString());
            }
            metadataDiscovery.RecordPoll();
            string[] next = trackerAdmission.TakeNextBatch(token);
            if (next.Length != 0)
            {
                current.AddTrackers(next);
                foreach (string tracker in next) metadataDiscovery.RecordTrackerAttempt(tracker,"started");
                await RecordTelemetryEventAsync(TorrentExperimentEventKind.MetadataTrackerRecovery,"native_submitted",next.Length).ConfigureAwait(false);
            }
            await Task.Delay(100,token).ConfigureAwait(false);
        }
    }
    private async Task CloseNativeAsync()
    {
        INativeTorrentEngine? current = nativeEngine;
        if (current is null) return;
        GetRuntimeSnapshot(); // Keep the final observed counters after the native token is released.
        await current.DisposeAsync().ConfigureAwait(false);
        if (ReferenceEquals(nativeEngine,current)) nativeEngine = null;
    }

    private async Task<ReadOnlyMemory<byte>?> TryDownloadExactMetadataAsync(
        string playbackMagnetUri,
        InfoHashes expectedInfoHashes,
        CancellationToken exactCancellationToken,
        CancellationToken userCancellationToken)
    {
        if (exactSourceMetadataDownloader is null ||
            !MagnetExactSource.TryGetHttpsTorrentUri(playbackMagnetUri, out Uri? exactSource) ||
            exactSource is null)
        {
            return null;
        }

        metadataDiscovery.RecordExactSource(exactSource.AbsoluteUri, "indiriliyor");
        await RecordTelemetryEventAsync(
            TorrentExperimentEventKind.ExactSourceStarted).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(exactCancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            ReadOnlyMemory<byte>? metadata = await exactSourceMetadataDownloader
                .TryDownloadAsync(exactSource, timeout.Token)
                .ConfigureAwait(false);
            if (metadata is null ||
                TryLoadMatchingExactMetadata(metadata.Value, expectedInfoHashes) is null)
            {
                metadataDiscovery.RecordExactSource(
                    exactSource.AbsoluteUri,
                    metadata is null
                        ? "15 saniye içinde alınamadı"
                        : "geçersiz veya info-hash eşleşmedi");
                return null;
            }

            metadataDiscovery.RecordExactSource(exactSource.AbsoluteUri, "doğrulandı");
            await RecordTelemetryEventAsync(
                TorrentExperimentEventKind.ExactSourceResolved).ConfigureAwait(false);
            return metadata;
        }
        catch (OperationCanceledException) when (!userCancellationToken.IsCancellationRequested)
        {
            metadataDiscovery.RecordExactSource(exactSource.AbsoluteUri, "15 saniye timeout");
            return null;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        { metadataDiscovery.RecordExactSource(exactSource.AbsoluteUri, error.GetType().Name); return null; }
    }

    private async Task StartTelemetryRunAsync(
        string sourceIdentity,
        InfoHashes requestedHashes,
        CancellationToken cancellationToken)
    {
        if (diagnosticsDirectory is null)
            return;

        await CompleteTelemetryRunAsync(
            TorrentExperimentOutcome.Canceled,
            "superseded").ConfigureAwait(false);
        try
        {
            // Native libtorrent does not restore the legacy DHT cache. Metadata
            // cache warmth is reported separately by metadata discovery events.
            TorrentExperimentRunMode runMode = TorrentExperimentRunMode.Cold;
            string applicationVersion =
                typeof(TorrentSession).Assembly.GetName().Version?.ToString() ?? "unknown";
            TorrentExperimentRunContext context = TorrentExperimentRunContext.Create(
                experimentOptions,
                runMode,
                sourceIdentity,
                OperatingSystem.IsWindows() ? "windows" : "unknown",
                applicationVersion);
            telemetryWriter = await TorrentExperimentArtifactWriter.CreateAsync(
                diagnosticsDirectory,
                context,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            telemetryRunStartedTimestamp = Stopwatch.GetTimestamp();
            telemetryMetadataMilliseconds = null;
            telemetryPlaybackOpenMilliseconds = null;
            telemetryFirstProgressMilliseconds = null;
            telemetryFirstReadMilliseconds = null;
            telemetryFirstPeerRecorded = 0;
            telemetrySeekId = 0;
            telemetryStartupFailure = null;
            telemetrySeekStartedMilliseconds = null;
            telemetrySeekMilliseconds = null;
            telemetrySeekStartBytes = 0;
            telemetryBytesRead = 0;
            telemetrySeekBytesRead = 0;
            telemetryFirstPayloadRecorded = false;
            telemetryReportedEvictionCount = 0;
            UpdatePlaybackDiagnostics(null, null);
            await telemetryWriter.RecordEventAsync(
                TorrentExperimentEventKind.RunStarted,
                experimentOptions.Preset.ToString(),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            telemetrySourceIdentity = new TorrentSourceIdentityEvidence(
                telemetryWriter.RunDirectory, context.RunId, requestedHashes,diagnosticsDirectory);
            _ = telemetrySourceIdentity.FlushAsync();
            telemetrySampler = new TorrentExperimentSampler(
                telemetryWriter,
                CaptureTelemetrySampleAsync);
            telemetrySampler.Start();
        }
        catch
        {
            if (telemetrySampler is not null)
                await telemetrySampler.DisposeAsync().ConfigureAwait(false);
            telemetrySampler = null;
            if (telemetryWriter is not null)
                await telemetryWriter.DisposeAsync().ConfigureAwait(false);
            telemetryWriter = null;
            telemetrySourceIdentity = null;
        }
    }

    private async ValueTask<TorrentExperimentSampleSnapshot> CaptureTelemetrySampleAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        TorrentRuntimeSnapshot status = GetRuntimeSnapshot();
        DateTimeOffset runtimeCapturedAtUtc = DateTimeOffset.UtcNow;
        telemetryBytesRead = status.SessionDownloadedBytes;
        if (status.ConnectedPeers > 0 && Interlocked.CompareExchange(ref telemetryFirstPeerRecorded,1,0) == 0)
            await RecordTelemetryEventAsync(TorrentExperimentEventKind.FirstConnectedPeer,"native_status_sample",TelemetryElapsedMilliseconds()).ConfigureAwait(false);
        if (!telemetryFirstPayloadRecorded && telemetryBytesRead > 0)
        {
            telemetryFirstPayloadRecorded = true;
            await RecordTelemetryEventAsync(TorrentExperimentEventKind.FirstPayloadReceived,"sampled_1s",telemetryBytesRead).ConfigureAwait(false);
        }
        if (status.EvictedPieces > telemetryReportedEvictionCount)
        {
            await RecordTelemetryEventAsync(TorrentExperimentEventKind.CacheEvicted,value:status.EvictedPieces-telemetryReportedEvictionCount).ConfigureAwait(false);
            telemetryReportedEvictionCount = status.EvictedPieces;
        }
        MediaReadSnapshot? reads;
        PlaybackDiagnosticObservation? playback;
        double? age;
        double? metadataAge;
        DateTimeOffset? metadataObservedAtUtc;
        lock (runtimeSnapshotGate)
        {
            reads=mediaReadDiagnostics?.Capture(); playback=playbackObservation;
            metadataObservedAtUtc = playback?.ObservedAtUtc;
            age=playback is null ? null : Stopwatch.GetElapsedTime(playbackObservationTimestamp).TotalMilliseconds;
            metadataAge = age;
            PlaybackTimelineDiagnosticSnapshot? timeline = playbackTimelineDiagnostics?.Capture();
            if (playback is not null && timeline is { Points.Count: > 0 })
            {
                PlaybackTimelineDiagnosticPoint latest = timeline.Points[^1];
                age = Math.Max(0, (timeline.CapturedTimestamp - latest.Timestamp) *
                    1000d / timeline.TimestampFrequency);
                playback = playback with
                {
                    ObservedAtUtc = latest.ObservedAtUtc,
                    State = latest.State,
                    PositionSeconds = latest.PositionSeconds,
                    PlaybackRate = latest.Rate,
                    Stalls = latest.Stalls,
                    TimelineTrace = timeline,
                };
            }
        }
        if (telemetryFirstReadMilliseconds is null && reads?.FirstDataCompletionAgeMilliseconds is { } completionAge)
        {
            telemetryFirstReadMilliseconds=Math.Max(0,TelemetryElapsedMilliseconds()-(long)completionAge);
            await RecordTelemetryEventAsync(TorrentExperimentEventKind.FirstReadCompleted,"consumer_data_elapsed_ms",telemetryFirstReadMilliseconds).ConfigureAwait(false);
        }
        // Native picker/transport details are unavailable unless explicitly exported; do not manufacture zero request evidence.
        JsonDocument? transport = null;
        try { transport = nativeEngine?.Status(); } catch (ObjectDisposedException) { }
        using (transport)
        {
            JsonElement data = transport?.RootElement ?? default;
            return new TorrentExperimentSampleSnapshot(LifecycleState.ToString(), status.ConnectedPeers,status.KnownPeers,
                status.DownloadBytesPerSecond,OptionalNumber(data,"uploadRate"),status.SessionDownloadedBytes,
                OptionalNumber(data,"uploadedBytes"),status.DownloadProgressPercent,
                pendingRequests:(int?)OptionalNumber(data,"pendingRequests"),
                p2pDownloadedBytes:OptionalNumber(data,"p2pDownloadedBytes"),webSeedDownloadedBytes:OptionalNumber(data,"webSeedDownloadedBytes"),
                playback:playback,playbackObservationAgeMilliseconds:age,mediaReads:reads,cache:status)
            {
                RuntimeCapturedAtUtc = runtimeCapturedAtUtc,
                PlaybackMetadataObservedAtUtc = metadataObservedAtUtc,
                PlaybackMetadataObservationAgeMilliseconds = metadataAge,
            };
        }
    }

    private async ValueTask RecordTelemetryEventAsync(
        TorrentExperimentEventKind kind,
        string? code = null,
        long? value = null)
    {
        TorrentExperimentArtifactWriter? writer = telemetryWriter;
        if (writer is null)
            return;
        try
        {
            await writer.RecordEventAsync(kind, code, value).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task CompleteTelemetryRunAsync(
        TorrentExperimentOutcome outcome,
        string outcomeCode)
    {
        TorrentExperimentSampler? sampler = telemetrySampler;
        telemetrySampler = null;
        if (sampler is not null)
        {
            try
            {
                await sampler.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }

        TorrentExperimentArtifactWriter? writer;
        TorrentSourceIdentityEvidence? sourceIdentity;
        lock (runtimeSnapshotGate)
        {
            writer = telemetryWriter;
            telemetryWriter = null;
            sourceIdentity = telemetrySourceIdentity;
            telemetrySourceIdentity = null;
            if (telemetryStartupFailure is { } failure)
            {
                outcome = failure.Outcome;
                outcomeCode = failure.Code;
            }
        }
        if (writer is null)
            return;
        try
        {
            if (sourceIdentity is not null)
                await sourceIdentity.FlushAsync().ConfigureAwait(false);
            try
            {
                await TorrentDiagnosticsBudget.WriteFileAsync(diagnosticsDirectory!,Path.Combine(writer.RunDirectory, "metadata-discovery.txt"),
                    System.Text.Encoding.UTF8.GetBytes(metadataDiscovery.Format())).ConfigureAwait(false);
            }
            catch { /* A diagnostic-file failure must not suppress the run summary. */ }
            await writer.CompleteAsync(new TorrentExperimentCompletion(
                outcome,
                outcomeCode,
                telemetryMetadataMilliseconds,
                telemetryPlaybackOpenMilliseconds,
                telemetryFirstReadMilliseconds,
                telemetrySeekMilliseconds,
                telemetryBytesRead,
                telemetrySeekBytesRead,
                firstProgressMilliseconds: telemetryFirstProgressMilliseconds)).ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            try
            {
                await writer.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private long TelemetryElapsedMilliseconds() =>
        telemetryRunStartedTimestamp == 0
            ? 0
            : Math.Max(
                0,
                (long)Stopwatch.GetElapsedTime(
                    telemetryRunStartedTimestamp,
                    Stopwatch.GetTimestamp()).TotalMilliseconds);

    private void SetLifecycleState(TorrentSessionLifecycleState state)
    {
        lock (runtimeSnapshotGate)
            SetLifecycleStateLocked(state);
    }

    private void SetLifecycleStateLocked(TorrentSessionLifecycleState state)
    {
        TorrentSessionLifecycle.ThrowIfInvalid(lifecycleState, state);
        lifecycleState = state;
    }

    private void TrySetMetadataOperationIdle(long operationGeneration)
    {
        lock (runtimeSnapshotGate)
        {
            if (metadataOperationGeneration == operationGeneration &&
                lifecycleState == TorrentSessionLifecycleState.MetadataPending)
            {
                SetLifecycleStateLocked(TorrentSessionLifecycleState.Idle);
            }
        }
    }

    private async Task CancelAndDrainPendingMetadataAsync()
    {
        CancellationTokenSource? cancellation;
        Task? completion;
        lock (runtimeSnapshotGate)
        {
            cancellation = pendingMetadataCancellation;
            completion = pendingMetadataCompletion;
            if (cancellation is null && completion is null)
                return;

            pendingMetadataCancellation = null;
            pendingMetadataCompletion = null;
            metadataOperationGeneration++;
            if (lifecycleState == TorrentSessionLifecycleState.MetadataPending)
                SetLifecycleStateLocked(TorrentSessionLifecycleState.Cleaning);
        }

        try
        {
            cancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        if (completion is null)
            return;

        try
        {
            await completion.WaitAsync(metadataDrainTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // A non-cooperative network implementation must not block Stop/Dispose.
            // The invalidated generation prevents its eventual result from publishing.
        }
    }

    public async Task<Stream> OpenVideoAsync(
        string torrentPath,
        string downloadDirectory,
        CancellationToken cancellationToken,
        CancellationToken startupDeadlineToken = default)
    {
        // Keep caller cancellation distinct from the startup deadline. A linked
        // token alone loses that reason before this method finalizes telemetry.
        using var operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, startupDeadlineToken);
        try
        {
            await streamingGate.WaitAsync(operationCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            startupDeadlineToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            NotifyPlaybackStartupFailure(TorrentExperimentOutcome.TimedOut, "torrent_startup_timeout");
            throw;
        }
        bool streamingStartAttempted = false;
        try
        {
            if (disposed || disposeStarted)
                throw new ObjectDisposedException(nameof(TorrentSession));

            TorrentDescriptor currentTorrent = torrent ?? throw new TorrentSessionException(
                TorrentSessionError.MetadataRequired,
                "Oynatma başlamadan önce torrent metadata bilgisi alınmalıdır.");

            TorrentFileDescriptor? requestedFile = currentTorrent.Files.FirstOrDefault(
                file => string.Equals(file.Path, torrentPath, StringComparison.Ordinal));
            if (requestedFile is null)
            {
                throw new TorrentSessionException(
                    TorrentSessionError.FileNotFound,
                    "Seçilen dosya torrent metadata bilgisinde bulunamadı.");
            }

            if (!new TorrentFileItem(requestedFile.Path, requestedFile.Length).IsSelectable)
            {
                throw new TorrentSessionException(
                    TorrentSessionError.UnsupportedMedia,
                    "Yalnızca desteklenen MP4 ve MKV dosyaları oynatılabilir.");
            }

            if (activeStream is not null)
                await StopStreamingCoreAsync().ConfigureAwait(false);
            Directory.CreateDirectory(downloadDirectory);

            await RecordTelemetryEventAsync(
                TorrentExperimentEventKind.PlaybackStarted).ConfigureAwait(false);

            streamingStartAttempted = true;
            LastStartupFailureSnapshot = null;
            return await OpenVideoCoreAsync(
                currentTorrent,
                torrentPath,
                operationCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException error)
        {
            if (startupDeadlineToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                NotifyPlaybackStartupFailure(TorrentExperimentOutcome.TimedOut, "torrent_startup_timeout");
            if (!streamingStartAttempted)
                throw;
            await ThrowAfterStreamingStartFailureAsync(error).ConfigureAwait(false);
            throw;
        }
        catch (TorrentSessionException error)
        {
            if (!streamingStartAttempted)
                throw;
            await ThrowAfterStreamingStartFailureAsync(error).ConfigureAwait(false);
            throw;
        }
        catch (Exception error)
        {
            if (!streamingStartAttempted)
                throw;
            var primary = new TorrentSessionException(
                TorrentSessionError.StreamingUnavailable,
                "Torrent video akışı başlatılamadı.",
                error);
            await ThrowAfterStreamingStartFailureAsync(primary).ConfigureAwait(false);
            throw primary;
        }
        finally
        {
            streamingGate.Release();
        }
    }

    public async Task StopStreamingAsync()
    {
        await CancelAndDrainPendingMetadataAsync().ConfigureAwait(false);
        await streamingGate.WaitAsync().ConfigureAwait(false);
        try { if (!disposed) await StopStreamingCoreAsync().ConfigureAwait(false); }
        finally { streamingGate.Release(); }
    }
    public Task<bool> RefreshPeersAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(activeStream is not null && nativeEngine is not null && nativeEngine.RefreshPeers());
    }
    private async Task<Exception?> CleanupStreamingCoreAsync()
    {
        await RecordTelemetryEventAsync(TorrentExperimentEventKind.CleanupStarted).ConfigureAwait(false);
        SetLifecycleState(TorrentSessionLifecycleState.Cleaning);
        Exception? failure = null;
        try { if (activeStream is not null) await activeStream.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { failure=error; }
        finally { activeStream=null; }
        try { await CloseNativeAsync().ConfigureAwait(false); }
        catch (Exception error) { failure=failure is null ? error : new AggregateException(failure,error); }
        bool creationPending;
        lock (runtimeSnapshotGate) creationPending = pendingNativeCreation is not null;
        if (creationPending)
        {
            var pending = new TimeoutException("Native torrent creation has not drained; retain session storage and retry cleanup.");
            failure = failure is null ? pending : new AggregateException(failure,pending);
        }
        if (nativeEngine is null && !creationPending && !disposeStarted)
            SetLifecycleState(torrent is null ? TorrentSessionLifecycleState.Idle : TorrentSessionLifecycleState.MetadataReady);
        await RecordTelemetryEventAsync(TorrentExperimentEventKind.CleanupCompleted, failure is null ? "success" : "failed").ConfigureAwait(false);
        return failure;
    }
    private async Task StopStreamingCoreAsync()
    {
        Exception? error=await CleanupStreamingCoreAsync().ConfigureAwait(false);
        await CompleteTelemetryRunAsync(error is null ? TorrentExperimentOutcome.Succeeded : TorrentExperimentOutcome.Failed,
            error is null ? "stopped" : "cleanup_failed").ConfigureAwait(false);
        if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
    }
    private async Task ThrowAfterStreamingStartFailureAsync(Exception primary)
    {
        LastStartupFailureSnapshot=GetRuntimeSnapshot();
        Exception? cleanup=await CleanupStreamingCoreAsync().ConfigureAwait(false);
        await CompleteTelemetryRunAsync(primary is OperationCanceledException ? TorrentExperimentOutcome.Canceled : TorrentExperimentOutcome.Failed,
            primary.GetType().Name).ConfigureAwait(false);
        ExceptionDispatchInfo.Capture(TorrentSessionCleanupCoordinator.CombineFailures(primary,cleanup)).Throw();
    }
    public async ValueTask DisposeAsync()
    {
        lock (runtimeSnapshotGate) disposeStarted=true;
        await CancelAndDrainPendingMetadataAsync().ConfigureAwait(false);
        await streamingGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return;
            Exception? error=await CleanupStreamingCoreAsync().ConfigureAwait(false);
            await CompleteTelemetryRunAsync(error is null ? TorrentExperimentOutcome.Succeeded : TorrentExperimentOutcome.Failed,
                error is null ? "disposed" : "dispose_cleanup_failed").ConfigureAwait(false);
            if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
            torrent=null; disposed=true;
            SetLifecycleState(TorrentSessionLifecycleState.Disposed);
        }
        finally { streamingGate.Release(); }
    }

    public async Task<IReadOnlyList<TorrentSubtitleData>> LoadSubtitlesAsync(IReadOnlyList<string> subtitlePaths, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subtitlePaths);
        await streamingGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed || disposeStarted,this);
            TorrentDescriptor current=torrent ?? throw new TorrentSessionException(TorrentSessionError.MetadataRequired,"Altyazı yüklenmeden önce metadata alınmalıdır.");
            INativeTorrentEngine engine=nativeEngine ?? throw new TorrentSessionException(TorrentSessionError.StreamingUnavailable,"Etkin video akışı gereklidir.");
            if (activeStream is null) throw new TorrentSessionException(TorrentSessionError.StreamingUnavailable,"Etkin video akışı gereklidir.");
            var result=new List<TorrentSubtitleData>();
            foreach (string path in SelectSafeSubtitlePaths(current,subtitlePaths))
            {
                TorrentFileDescriptor file=current.Files.Single(item=>item.Path==path);
                await using var stream=new NativeTorrentStream(engine,file.Index,file.Length,current.PieceLength,file.OffsetInTorrent,ownsReadAhead:false);
                using var output=new MemoryStream(checked((int)file.Length));
                await stream.CopyToAsync(output,64*1024,cancellationToken).ConfigureAwait(false);
                result.Add(new TorrentSubtitleData(path,TorrentSubtitleSelector.InferLanguage(path),output.ToArray()));
            }
            return result;
        }
        finally { streamingGate.Release(); }
    }
    private async Task<Stream> OpenVideoCoreAsync(TorrentDescriptor currentTorrent,string torrentPath,CancellationToken cancellationToken)
    {
        if (nativeEngine is null)
        {
            Directory.CreateDirectory(sessionDirectory);
            string metainfoPath=Path.Combine(sessionDirectory,"session.torrent");
            await File.WriteAllBytesAsync(metainfoPath,currentTorrent.RawBytes.ToArray(),cancellationToken).ConfigureAwait(false);
            await CreateNativeEngineAsync(Configuration(metainfoPath,"torrent",false,currentTorrent.IsPrivate ? [] : playbackTrackers),cancellationToken).ConfigureAwait(false);
        }
        INativeTorrentEngine currentEngine = nativeEngine ?? throw new InvalidOperationException("Native engine creation completed without an owner.");
        currentTorrent=await WaitNativeMetadataAsync(currentEngine,currentTorrent.InfoHashes,cancellationToken).ConfigureAwait(false);
        torrent=currentTorrent;
        TorrentFileDescriptor file=currentTorrent.Files.Single(item=>item.Path==torrentPath && !item.IsPad);
        currentEngine.SelectFile(file.Index);
        if (!currentTorrent.IsPrivate) currentEngine.AddTrackers(playbackTrackers);
        await RecordTelemetryEventAsync(TorrentExperimentEventKind.PrioritiesApplied,value:currentTorrent.Files.Count).ConfigureAwait(false);
        telemetrySourceIdentity?.RecordSelectedFile(currentTorrent,file.Index,file.Path,file.Length,file.OffsetInTorrent);
        await RecordTelemetryEventAsync(TorrentExperimentEventKind.SelectedFile,$"file_{file.Index}_piece_bytes_{currentTorrent.PieceLength}",file.Length).ConfigureAwait(false);
        activeStream=new NativeTorrentStream(currentEngine,file.Index,file.Length,currentTorrent.PieceLength,file.OffsetInTorrent);
        using var recoveryCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task recovery = currentTorrent.IsPrivate ? Task.CompletedTask : RunStartupTrackerRecoveryAsync(currentEngine,recoveryCancellation.Token);
        try
        {
            await TorrentStartupProbe.PrepareAsync(activeStream, file.Path, file.Length,
                () => RecordTelemetryEventAsync(TorrentExperimentEventKind.TailRequested),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            recoveryCancellation.Cancel();
            try { await recovery.ConfigureAwait(false); }
            catch (OperationCanceledException) when (recoveryCancellation.IsCancellationRequested) { }
        }
        SetLifecycleState(TorrentSessionLifecycleState.Streaming);
        telemetryPlaybackOpenMilliseconds=TelemetryElapsedMilliseconds();
        await RecordTelemetryEventAsync(TorrentExperimentEventKind.HeadReady).ConfigureAwait(false);
        await RecordTelemetryEventAsync(TorrentExperimentEventKind.PlaybackOpened,value:telemetryPlaybackOpenMilliseconds).ConfigureAwait(false);
        return activeStream;
    }
    private Task RunStartupTrackerRecoveryAsync(INativeTorrentEngine engine,CancellationToken token) =>
        TrackerProgressRecovery.RunAsync(TorrentTrackerList.Distinct(MagnetPlaybackPolicy.DefaultTrackers,2,playbackTrackers.ToHashSet(StringComparer.OrdinalIgnoreCase)),
            cancellation => { cancellation.ThrowIfCancellationRequested(); using var state = engine.Status(); return Task.FromResult(Number(state.RootElement,"downloadedBytes")); },
            () => LifecycleState == TorrentSessionLifecycleState.Streaming,
            (tracker,cancellation) => { cancellation.ThrowIfCancellationRequested(); engine.AddTrackers([tracker]); return Task.CompletedTask; },
            (tracker,result) => { _ = RecordTelemetryEventAsync(TorrentExperimentEventKind.StreamingTrackerRecovery,result == "finished" ? "native_submitted" : result); },token);

    private static string[] SelectSafeSubtitlePaths(
        TorrentDescriptor currentTorrent,
        IReadOnlyList<string> requestedPaths)
    {
        long totalBytes = 0;
        var selected = new List<string>();
        foreach (string requestedPath in requestedPaths
                     .Distinct(StringComparer.Ordinal)
                     .Take(TorrentSubtitleSelector.MaximumSubtitleCount))
        {
            TorrentFileDescriptor? file = currentTorrent.Files.FirstOrDefault(
                candidate => string.Equals(
                    candidate.Path,
                    requestedPath,
                    StringComparison.Ordinal));
            if (file is null ||
                file.Length <= 0 ||
                file.Length > TorrentSubtitleSelector.MaximumSubtitleBytes ||
                !new TorrentFileItem(file.Path, file.Length).IsSubtitle ||
                totalBytes + file.Length > TorrentSubtitleSelector.MaximumTotalSubtitleBytes)
            {
                continue;
            }

            selected.Add(file.Path);
            totalBytes += file.Length;
        }

        return selected.ToArray();
    }
}
