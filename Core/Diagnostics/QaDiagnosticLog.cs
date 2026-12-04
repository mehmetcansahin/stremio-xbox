using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Diagnostics;

/// <summary>
/// One QA diagnostic line. The caller only captures values; formatting,
/// redaction and serialization run later on the log's background writer.
/// </summary>
public abstract class QaDiagnosticRecord
{
    protected QaDiagnosticRecord(string kind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        Kind = kind;
    }

    public string Kind { get; }

    public DateTimeOffset Utc { get; init; } = DateTimeOffset.UtcNow;

    public int ManagedThreadId { get; init; } = Environment.CurrentManagedThreadId;

    /// <summary>Writes the record's own properties; free text must be redacted with the salt.</summary>
    public abstract void WriteFields(Utf8JsonWriter json, string redactionSalt);
}

/// <summary>
/// A message with an optional exception chain and the calling member. In
/// Release/NativeAOT a stack stops at the WinRT ABI boundary (and a faulted
/// TaskCompletionSource exception has none), so the caller is the reliable
/// origin. Exception messages are kept, after redaction.
/// </summary>
public sealed class QaMessageRecord : QaDiagnosticRecord
{
    public const int MaximumExceptions = 4;
    public const int MaximumStackLength = 4096;

    public QaMessageRecord(string kind, string message, Exception? exception = null,
        string? caller = null, int callerLine = 0)
        : base(kind)
    {
        Message = message ?? "";
        Exception = exception;
        Caller = string.IsNullOrEmpty(caller) ? null : caller;
        CallerLine = callerLine;
    }

    public string Message { get; }

    public Exception? Exception { get; }

    public string? Caller { get; }

    public int CallerLine { get; }

    public override void WriteFields(Utf8JsonWriter json, string redactionSalt)
    {
        json.WriteString("message", QaDiagnosticRedaction.RedactText(Message, redactionSalt));
        if (Caller is not null)
        {
            json.WriteString("caller", Caller);
            if (CallerLine > 0)
                json.WriteNumber("callerLine", CallerLine);
        }
        if (Exception is null)
            return;

        json.WriteStartArray("exceptions");
        // Breadth-first like CrashLog, so every AggregateException fault counts.
        var pending = new Queue<Exception>();
        pending.Enqueue(Exception);
        for (int count = 0; pending.Count > 0 && count < MaximumExceptions; count++)
        {
            Exception current = pending.Dequeue();
            json.WriteStartObject();
            json.WriteString("type", current.GetType().FullName);
            json.WriteString("hresult", "0x" + current.HResult.ToString("X8", CultureInfo.InvariantCulture));
            json.WriteString("message", QaDiagnosticRedaction.RedactText(current.Message, redactionSalt));
            string? stack = current.StackTrace;
            if (string.IsNullOrWhiteSpace(stack))
                json.WriteNull("stack");
            else
                json.WriteString("stack", stack.Length > MaximumStackLength
                    ? stack[..MaximumStackLength]
                    : stack.TrimEnd());
            json.WriteEndObject();
            if (current is AggregateException aggregate)
            {
                foreach (Exception inner in aggregate.InnerExceptions)
                    pending.Enqueue(inner);
            }
            else if (current.InnerException is { } inner)
            {
                pending.Enqueue(inner);
            }
        }
        json.WriteEndArray();
    }
}

/// <summary>
/// Bounded QA diagnostics log (NDJSON in <see cref="DirectoryName"/>). Each
/// launch writes its own <see cref="LaunchNdjsonFiles"/> parts, so a QA run
/// with many cold launches keeps every launch until the total cap.
/// Recording only enqueues; a background task serializes and writes, so a
/// caller on the UI thread never waits for storage. A full queue drops
/// records and the next line reports how many. Repeats from one call site
/// are rate-limited by <see cref="QaRecordThrottle"/>.
/// </summary>
public sealed class QaDiagnosticLog : IAsyncDisposable
{
    public const string Schema = "stremio.qa-diagnostics.v1";
    public const string DirectoryName = "QaDiagnostics";
    public const string FilePrefix = "qa-log";
    // A launch measured 120-240 KiB on Xbox, a 30-minute playback ~1.5 MiB;
    // 8 MiB keeps dozens of launches and one launch at most 4 MiB.
    public const int DefaultFileLimitBytes = 512 * 1024;
    public const int DefaultTotalLimitBytes = 8 * 1024 * 1024;
    public const int DefaultMaxFiles = 64;
    public const int DefaultQueueCapacity = 4096;
    private static readonly TimeSpan StorageRetryDelay = TimeSpan.FromSeconds(5);
    // Ended throttle windows are reported even when no new record arrives.
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(15);
    // Pulled files are read as text; keep '<path:..>' and non-ASCII messages
    // legible instead of \u-escaped. The lines are never embedded in HTML.
    private static readonly JsonWriterOptions LineOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
    private readonly ConcurrentQueue<QaDiagnosticRecord> queue = new();
    private readonly SemaphoreSlim signal = new(0);
    private readonly CancellationTokenSource stopping = new();
    private readonly LaunchNdjsonFiles files;
    private readonly int queueCapacity;
    private readonly TimeProvider clock;
    private readonly Task worker;
    private int pending, signaled, disposed;
    private long dropped;
    // Writer-task state.
    private readonly QaRecordThrottle throttle = new();
    private long sequence, storageFailures;
    private DateTimeOffset storageRetryAt = DateTimeOffset.MinValue;

    public QaDiagnosticLog(string directory, string? launchId = null,
        long fileLimitBytes = DefaultFileLimitBytes, long totalLimitBytes = DefaultTotalLimitBytes,
        int maxFiles = DefaultMaxFiles, int queueCapacity = DefaultQueueCapacity, TimeProvider? clock = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(queueCapacity, 1);
        LaunchId = string.IsNullOrWhiteSpace(launchId)
            ? Guid.NewGuid().ToString("N")[..12]
            : launchId;
        this.queueCapacity = queueCapacity;
        this.clock = clock ?? TimeProvider.System;
        files = new LaunchNdjsonFiles(directory, FilePrefix, LaunchId, this.clock.GetUtcNow(),
            fileLimitBytes, totalLimitBytes, maxFiles);
        worker = Task.Run(RunAsync);
    }

    /// <summary>Identifies this process's lines and salts its URL fingerprints.</summary>
    public string LaunchId { get; }

    public bool Record(QaDiagnosticRecord? record)
    {
        if (record is null || Volatile.Read(ref disposed) != 0)
            return false;
        if (Interlocked.Increment(ref pending) > queueCapacity)
        {
            Interlocked.Decrement(ref pending);
            Interlocked.Increment(ref dropped);
            return false;
        }

        queue.Enqueue(record);
        Signal();
        return true;
    }

    /// <summary>Completes once every earlier record is written and flushed (or dropped).</summary>
    public Task FlushAsync()
    {
        if (Volatile.Read(ref disposed) != 0)
            return Task.CompletedTask;
        var marker = new FlushMarker();
        queue.Enqueue(marker);
        Signal();
        return marker.Completion.Task;
    }

    /// <summary>For crash paths: waits a bounded time for earlier records to reach the file.</summary>
    public bool TryFlush(TimeSpan timeout)
    {
        try
        {
            return FlushAsync().Wait(timeout);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        stopping.Cancel();
        await worker.ConfigureAwait(false);
        stopping.Dispose();
    }

    private void Signal()
    {
        if (Interlocked.Exchange(ref signaled, 1) == 0)
            signal.Release();
    }

    private async Task RunAsync()
    {
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                if (await signal.WaitAsync(SweepInterval, stopping.Token).ConfigureAwait(false))
                    Volatile.Write(ref signaled, 0);
                await DrainAsync().ConfigureAwait(false);
                await WriteSuppressedAsync(force: false).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // A diagnostics failure must never surface in the app.
        }

        try
        {
            await DrainAsync().ConfigureAwait(false);
            await WriteSuppressedAsync(force: true).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
        finally
        {
            try { await files.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
            // Release anyone still waiting on a flush after the final drain.
            while (queue.TryDequeue(out QaDiagnosticRecord? left))
                (left as FlushMarker)?.Completion.TrySetResult();
        }
    }

    private async Task DrainAsync()
    {
        bool written = false;
        while (queue.TryDequeue(out QaDiagnosticRecord? record))
        {
            if (record is FlushMarker marker)
            {
                // A flush (crash, suspension) also reports pending suppressions.
                written |= await WriteSuppressedAsync(force: true).ConfigureAwait(false);
                if (written)
                    await TryFlushFileAsync().ConfigureAwait(false);
                written = false;
                marker.Completion.TrySetResult();
                continue;
            }

            Interlocked.Decrement(ref pending);
            if (throttle.Admit(record, out bool admitted) is { } summary)
                written |= await WriteAsync(summary).ConfigureAwait(false);
            if (admitted)
                written |= await WriteAsync(record).ConfigureAwait(false);
        }

        if (written)
            await TryFlushFileAsync().ConfigureAwait(false);
    }

    private async Task<bool> WriteSuppressedAsync(bool force)
    {
        bool written = false;
        foreach (QaSuppressedRecord summary in throttle.Sweep(clock.GetUtcNow(), force))
            written |= await WriteAsync(summary).ConfigureAwait(false);
        if (written && !force)
            await TryFlushFileAsync().ConfigureAwait(false);
        return written;
    }

    private async Task<bool> WriteAsync(QaDiagnosticRecord record)
    {
        if (clock.GetUtcNow() < storageRetryAt)
        {
            Interlocked.Increment(ref dropped);
            return false;
        }

        long droppedBefore = Interlocked.Exchange(ref dropped, 0);
        byte[] line = Serialize(record, droppedBefore);
        bool appended;
        try
        {
            appended = await files.AppendAsync(line).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Typically a sharing violation while a file is being pulled.
            appended = false;
            storageFailures++;
            storageRetryAt = clock.GetUtcNow() + StorageRetryDelay;
        }

        if (appended)
        {
            storageFailures = 0;
            return true;
        }

        // The next line that reaches the file reports this one too.
        Interlocked.Add(ref dropped, droppedBefore + 1);
        return false;
    }

    private async Task TryFlushFileAsync()
    {
        try
        {
            await files.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            storageRetryAt = clock.GetUtcNow() + StorageRetryDelay;
        }
    }

    private byte[] Serialize(QaDiagnosticRecord record, long droppedBefore)
    {
        long lineSequence = ++sequence;
        try
        {
            return SerializeLine(record, lineSequence, droppedBefore);
        }
        catch (Exception error)
        {
            // A record that cannot serialize still leaves a trace of its kind.
            return SerializeLine(new QaMessageRecord("record-failed",
                record.Kind + ": " + error.GetType().FullName) { Utc = record.Utc },
                lineSequence, droppedBefore);
        }
    }

    private byte[] SerializeLine(QaDiagnosticRecord record, long lineSequence, long droppedBefore)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, LineOptions))
        {
            json.WriteStartObject();
            json.WriteString("schema", Schema);
            json.WriteNumber("seq", lineSequence);
            json.WriteString("utc", record.Utc);
            json.WriteString("launch", LaunchId);
            json.WriteNumber("thread", record.ManagedThreadId);
            json.WriteString("kind", record.Kind);
            if (droppedBefore > 0)
                json.WriteNumber("droppedBefore", droppedBefore);
            if (storageFailures > 0)
                json.WriteNumber("storageFailures", storageFailures);
            record.WriteFields(json, LaunchId);
            json.WriteEndObject();
        }
        return buffer.ToArray();
    }

    private sealed class FlushMarker() : QaDiagnosticRecord("flush")
    {
        public TaskCompletionSource Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override void WriteFields(Utf8JsonWriter json, string redactionSalt)
        {
        }
    }
}
