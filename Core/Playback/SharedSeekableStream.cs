using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Playback;

public sealed class SharedSeekableStream : IAsyncDisposable
{
    private static readonly TimeSpan DefaultDisposalDrainTimeout = TimeSpan.FromSeconds(5);
    private readonly Stream stream;
    private readonly Func<long, Memory<byte>, CancellationToken, Task<int>>? positionedRead;
    private readonly SemaphoreSlim readGate = new(1, 1);
    private readonly object lifetimeGate = new();
    private readonly CancellationTokenSource disposalCancellation = new();
    private readonly TaskCompletionSource activeReadsDrained =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource disposalCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TimeSpan disposalDrainTimeout;
    private int viewCount;
    private long nextViewId;
    private int activeReads;
    private bool disposalRequested;
    private bool sourceDisposalStarted;

    public SharedSeekableStream(
        Stream stream,
        TimeSpan? disposalDrainTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead || !stream.CanSeek)
            throw new ArgumentException("Akış okunabilir ve seek edilebilir olmalıdır.", nameof(stream));

        this.stream = stream;
        Func<long, Memory<byte>, CancellationToken, Task<int>>? reader =
            stream is IPositionedMediaStream positioned ? positioned.ReadAtAsync : null;
        positionedRead = reader;
        this.disposalDrainTimeout = disposalDrainTimeout ?? DefaultDisposalDrainTimeout;
        if (this.disposalDrainTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(disposalDrainTimeout));
    }

    public long Length => stream.Length;

    public MediaReadDiagnostics ReadDiagnostics { get; } = new();

    public SeekableStreamView CreateView(long position = 0)
    {
        lock (lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(disposalRequested || sourceDisposalStarted, this);
            viewCount++;
            return new SeekableStreamView(this, Clamp(position), ++nextViewId);
        }
    }

    internal bool IsDisposalRequested
    {
        get { lock (lifetimeGate) return disposalRequested; }
    }

    internal long Clamp(long position)
    {
        return Math.Clamp(position, 0, Length);
    }

    internal async ValueTask<int> ReadAtAsync(
        long position,
        Memory<byte> buffer,
        CancellationToken cancellationToken)
    {
        BeginRead();
        try
        {
            using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                disposalCancellation.Token);
            if (positionedRead is not null)
            {
                return await positionedRead(position, buffer, linkedCancellation.Token)
                    .ConfigureAwait(false);
            }

            await readGate.WaitAsync(linkedCancellation.Token).ConfigureAwait(false);
            try
            {
                stream.Seek(position, SeekOrigin.Begin);
                return await stream.ReadAsync(buffer, linkedCancellation.Token).ConfigureAwait(false);
            }
            finally
            {
                readGate.Release();
            }
        }
        finally
        {
            EndRead();
        }
    }

    private void BeginRead()
    {
        lock (lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(disposalRequested || sourceDisposalStarted, this);
            activeReads++;
        }
    }

    private void EndRead()
    {
        lock (lifetimeGate)
        {
            activeReads--;
            if (disposalRequested && activeReads == 0)
                activeReadsDrained.TrySetResult();
        }
    }

    internal void ReleaseView()
    {
        lock (lifetimeGate)
        {
            if (viewCount <= 0)
                return;

            viewCount--;
        }
    }

    internal void RequestDisposal()
    {
        lock (lifetimeGate)
        {
            if (disposalRequested)
                return;

            disposalRequested = true;
            sourceDisposalStarted = true;
            if (activeReads == 0)
                activeReadsDrained.TrySetResult();
        }

        disposalCancellation.Cancel();
        _ = DrainAndDisposeSourceAsync();
    }

    internal Task WaitForDisposalAsync()
    {
        return disposalCompletion.Task;
    }

    public async ValueTask DisposeAsync()
    {
        RequestDisposal();
        await disposalCompletion.Task.ConfigureAwait(false);
    }

    private async Task DrainAndDisposeSourceAsync()
    {
        try
        {
            bool readsDrained = await WaitWithinAsync(
                activeReadsDrained.Task,
                disposalDrainTimeout).ConfigureAwait(false);

            int leakedViews;
            int readsStillActive;
            lock (lifetimeGate)
            {
                leakedViews = viewCount;
                readsStillActive = activeReads;
            }

            if (!readsDrained || leakedViews > 0)
            {
                Trace.TraceWarning(
                    "SharedSeekableStream cleanup forced after drain window; " +
                    $"activeReads={readsStillActive}, leakedViews={leakedViews}.");
            }

            Task sourceDisposal = stream.DisposeAsync().AsTask();
            if (!await WaitWithinAsync(sourceDisposal, disposalDrainTimeout).ConfigureAwait(false))
            {
                Trace.TraceWarning(
                    "SharedSeekableStream source disposal exceeded the bounded drain window.");
                _ = sourceDisposal.ContinueWith(
                    static task => _ = task.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            else
            {
                await sourceDisposal.ConfigureAwait(false);
            }

            disposalCompletion.TrySetResult();
        }
        catch (Exception error)
        {
            disposalCompletion.TrySetException(error);
        }
        finally
        {
            disposalCancellation.Dispose();
        }
    }

    private static async Task<bool> WaitWithinAsync(Task operation, TimeSpan timeout)
    {
        using var timeoutCancellation = new CancellationTokenSource();
        Task delay = Task.Delay(timeout, timeoutCancellation.Token);
        Task completed = await Task.WhenAny(operation, delay).ConfigureAwait(false);
        if (ReferenceEquals(completed, operation))
        {
            timeoutCancellation.Cancel();
            return true;
        }

        return false;
    }
}

public sealed class SeekableStreamView : IDisposable
{
    private readonly SharedSeekableStream shared;
    private readonly long viewId;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object cursorGate = new();
    private CancellationTokenSource cursorCancellation = new();
    private long cursorGeneration;
    private long position;
    private bool disposed;

    internal SeekableStreamView(SharedSeekableStream shared, long position, long viewId)
    {
        this.shared = shared;
        this.position = position;
        this.viewId = viewId;
    }

    public long Length => shared.Length;

    public long Position => Interlocked.Read(ref position);

    public void Seek(long newPosition)
    {
        CancellationTokenSource previous;
        lock (cursorGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            previous = cursorCancellation;
            cursorCancellation = new CancellationTokenSource();
            cursorGeneration++;
            Interlocked.Exchange(ref position, shared.Clamp(newPosition));
        }
        // A reader abandoned by the demuxer must release its old piece wait.
        // Cancel outside the lock: cancellation can complete a read inline.
        previous.Cancel();
        previous.Dispose();
    }

    public async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken)
    {
        CancellationTokenSource readCancellation;
        long readGeneration;
        long diagnosticRead;
        lock (cursorGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            readCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, cursorCancellation.Token);
            readGeneration = cursorGeneration;
            diagnosticRead = shared.ReadDiagnostics.Begin(Position, viewId, readGeneration, buffer.Length);
        }
        using var cancellation = readCancellation;
        bool gateHeld = false;
        bool sourceCompleted = false;
        bool staleCompletion = false;
        int bytes = -1;
        MediaReadCancellation canceled = MediaReadCancellation.None;
        try
        {
            await gate.WaitAsync(cancellation.Token).ConfigureAwait(false);
            gateHeld = true;
            long currentPosition;
            lock (cursorGate)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                if (disposed || readGeneration != cursorGeneration)
                    throw new OperationCanceledException(cancellation.Token);
                currentPosition = Position;
            }
            shared.ReadDiagnostics.SourceReadStarted(diagnosticRead, currentPosition);
            using var correlation = MediaReadCorrelation.Enter(shared.ReadDiagnostics, diagnosticRead);
            int read = await shared.ReadAtAsync(
                currentPosition,
                buffer,
                cancellation.Token).ConfigureAwait(false);
            sourceCompleted = true;
            lock (cursorGate)
            {
                // Even a source that ignores cancellation may finish after a
                // seek. Never publish its bytes or overwrite the newer cursor.
                cancellation.Token.ThrowIfCancellationRequested();
                if (disposed || readGeneration != cursorGeneration)
                    throw new OperationCanceledException(cancellation.Token);
                Interlocked.Exchange(ref position, checked(currentPosition + read));
            }
            bytes = read;
            return read;
        }
        catch (OperationCanceledException)
        {
            lock (cursorGate)
            {
                staleCompletion = sourceCompleted && (disposed || readGeneration != cursorGeneration);
                canceled = disposed ? MediaReadCancellation.ViewDisposed
                    : readGeneration != cursorGeneration ? MediaReadCancellation.Seek
                    : cancellationToken.IsCancellationRequested ? MediaReadCancellation.Caller
                    : shared.IsDisposalRequested ? MediaReadCancellation.OwnerDisposed
                    : MediaReadCancellation.Source;
            }
            throw;
        }
        finally
        {
            shared.ReadDiagnostics.End(diagnosticRead, bytes, canceled, staleCompletion);
            if (gateHeld)
                gate.Release();
        }
    }

    public void Dispose()
    {
        CancellationTokenSource cancellation;
        lock (cursorGate)
        {
            if (disposed)
                return;
            disposed = true;
            cancellation = cursorCancellation;
        }
        try { cancellation.Cancel(); }
        finally
        {
            cancellation.Dispose();
            shared.ReleaseView();
        }
    }
}
