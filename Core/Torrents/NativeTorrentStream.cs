using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Playback;

namespace Stremio.Torrents;

internal sealed class NativeTorrentStream(INativeTorrentEngine engine, int fileIndex, long length,
    int pieceLengthBytes, long fileOffsetInTorrent, bool ownsReadAhead = true)
    : Stream, IPositionedMediaStream, ITorrentBufferSource
{
    private readonly object gate = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim cursorGate = new(1, 1);
    private readonly Dictionary<long, (long Epoch, long Position, int RequestedBytes, CancellationToken Token)> reads = new();
    private long nextRead, epoch, position;
    private long frontierRead;
    private long? frontier;
    private long hintRead, hintEpoch, hintRevision;
    private bool hintActive;
    private bool closing;

    public async Task<int> ReadAtAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (offset < 0 || offset > length) throw new ArgumentOutOfRangeException(nameof(offset));
        int count = (int)Math.Min(Math.Min(buffer.Length, 1024 * 1024), length - offset);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        long id, readEpoch;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closing, this);
            readEpoch = epoch;
            reads.Add(id = ++nextRead, (epoch, offset, count, cancellation.Token));
        }
        using var cancelReadAhead = cancellation.Token.Register(() => InvalidateReadAhead(id, readEpoch));
        try
        {
            cancellation.Token.ThrowIfCancellationRequested();
            if (count == 0) return 0;
            Task<int> operation;
            lock (gate)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                if (readEpoch != epoch)
                    throw new OperationCanceledException("Torrent read belongs to an earlier seek epoch.");
                // Engine registration is synchronous before its first await;
                // an epoch reset therefore fences queued as well as live reads.
                operation = engine.ReadAtAsync(fileIndex, offset, buffer[..count], cancellation.Token);
            }
            int read = await operation.ConfigureAwait(false);
            cancellation.Token.ThrowIfCancellationRequested();
            if (read <= 0 || read > count) throw new EndOfStreamException("Native torrent read returned an invalid byte count before EOF.");
            lock (gate)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                if (readEpoch == epoch && id > frontierRead)
                {
                    frontierRead = id;
                    frontier = offset + read;
                }
            }
            return read;
        }
        catch
        {
            InvalidateReadAhead(id, readEpoch);
            throw;
        }
        finally
        {
            lock (gate) { reads.Remove(id); if (closing && reads.Count == 0) drained.TrySetResult(); }
        }
    }
    public long BeginBufferingEpoch()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closing, this);
            frontier = null;
            frontierRead = nextRead;
            ++epoch;
            if (ownsReadAhead) engine.ResetReadWaits(fileIndex);
            ClearReadAhead();
            return epoch;
        }
    }
    private void InvalidateReadAhead(long readId, long readEpoch)
    {
        lock (gate)
        {
            if (closing || readEpoch != epoch) return;
            if (readId >= frontierRead)
            {
                frontierRead = readId;
                frontier = null;
            }
            // An abandoned view must not cancel a newer view's published hint.
            if (hintActive && hintEpoch == readEpoch && hintRead == readId)
                ClearReadAhead(bestEffort: true);
        }
    }
    private void ClearReadAhead(bool bestEffort = false)
    {
        hintActive = false;
        hintRevision++;
        if (!ownsReadAhead) return;
        try { using (engine.Buffer(fileIndex, 0, 0, true)) { } }
        catch (ObjectDisposedException) { /* The session already owns shutdown. */ }
        catch (Exception error) when (bestEffort)
        {
            // Cancellation callbacks and teardown must still drain the read.
            Trace.TraceWarning($"Torrent read-ahead invalidation failed: {error.GetType().Name}.");
        }
    }
    public Task<TorrentBufferSnapshot> CaptureBufferAsync(long targetBytes, CancellationToken token,
        long? initialPosition = null, long? expectedEpoch = null, bool updateScheduling = true)
    {
        token.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(targetBytes);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closing, this);
            token.ThrowIfCancellationRequested();
            long sampledEpoch = epoch;
            var pending = reads.Where(pair => pair.Value.Epoch == epoch && !pair.Value.Token.IsCancellationRequested)
                .OrderBy(pair => pair.Key).FirstOrDefault();
            bool current = pending.Key != 0;
            bool located = current || initialPosition.HasValue || frontier.HasValue;
            // The initial head is only a bootstrap fallback. Once the decoder
            // has read, never restore it over the current epoch's frontier.
            long offset = Math.Clamp(current ? pending.Value.Position : frontier ?? initialPosition ?? Position, 0, length);
            bool valid = !expectedEpoch.HasValue || expectedEpoch == sampledEpoch;
            // Submission and seek invalidation are one ordered operation. A
            // positioned decoder read does not advance Stream.Position.
            bool schedule = ownsReadAhead && updateScheduling && valid && located;
            long target = Math.Min(targetBytes, length - offset);
            long submittedHint = 0;
            if (schedule)
            {
                submittedHint = ++hintRevision;
                hintActive = target > 0;
                hintRead = current ? pending.Key : frontier.HasValue ? frontierRead : 0;
                hintEpoch = sampledEpoch;
            }
            using JsonDocument document = engine.Buffer(fileIndex, offset, target, schedule);
            DateTimeOffset observedAtUtc = DateTimeOffset.UtcNow;
            JsonElement data = document.RootElement;
            long contiguous = data.GetProperty("contiguousBytes").GetInt64();
            double wait = data.TryGetProperty("pieceWaitMilliseconds", out var value) ? value.GetDouble() : 0;
            double? totalWait = data.TryGetProperty("totalPieceWaitMilliseconds", out var totalPiece) && totalPiece.ValueKind == JsonValueKind.Number ? totalPiece.GetDouble() : null;
            double? totalDisk = data.TryGetProperty("totalDiskReadMilliseconds", out var totalRead) && totalRead.ValueKind == JsonValueKind.Number ? totalRead.GetDouble() : null;
            bool readCanceled = current && pending.Value.Token.IsCancellationRequested;
            if (schedule && submittedHint == hintRevision && (token.IsCancellationRequested || readCanceled))
                ClearReadAhead(bestEffort: true);
            token.ThrowIfCancellationRequested();
            if (readCanceled) { current = false; contiguous = 0; }
            return Task.FromResult(new TorrentBufferSnapshot(sampledEpoch, current && valid, offset, length,
                valid && located ? Math.Clamp(contiguous, 0, length - offset) : 0, current && valid ? wait : 0, totalWait, totalDisk,
                pieceLengthBytes, fileOffsetInTorrent, current && valid ? pending.Value.RequestedBytes : 0)
            {
                ObservedAtUtc = observedAtUtc,
                HasReadPosition = valid && located && !readCanceled,
                WarmedReadAheadBytes = valid && located && data.TryGetProperty("warmedReadAheadBytes", out var warmed) &&
                    warmed.ValueKind == JsonValueKind.Number ? warmed.GetInt64() : null,
            });
        }
    }
    private Task DrainAsync()
    {
        bool cancel = false;
        Task result;
        lock (gate)
        {
            if (!closing)
            {
                closing = true;
                frontier = null;
                ClearReadAhead(bestEffort: true);
                cancel = true;
            }
            if (reads.Count == 0) drained.TrySetResult();
            result = drained.Task;
        }
        // A cancellation callback can wait for gate on another thread.
        if (cancel) lifetime.Cancel();
        return result;
    }
    public override ValueTask DisposeAsync() => new(DrainAsync());
    protected override void Dispose(bool disposing) { if (disposing) _ = DrainAsync(); base.Dispose(disposing); }
    public override bool CanRead => !closing;
    public override bool CanSeek => !closing;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get => Interlocked.Read(ref position); set => Seek(value, SeekOrigin.Begin); }
    public override long Seek(long offset, SeekOrigin origin)
    {
        ObjectDisposedException.ThrowIf(closing, this);
        long target = checked((origin switch { SeekOrigin.Begin => 0, SeekOrigin.Current => Position, SeekOrigin.End => length,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)) }) + offset);
        if (target < 0 || target > length) throw new IOException("Seek is outside the media file.");
        Interlocked.Exchange(ref position, target);
        return target;
    }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await cursorGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { int count = await ReadAtAsync(Position, buffer, cancellationToken).ConfigureAwait(false); Interlocked.Add(ref position, count); return count; }
        finally { cursorGate.Release(); }
    }
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
