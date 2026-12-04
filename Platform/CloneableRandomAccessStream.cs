using System;
using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace Stremio.Playback;

/// <summary>
/// Exposes a seekable .NET stream as a clone-capable, read-only WinRT stream.
/// Media Foundation can create independent readers without sharing a cursor.
/// </summary>
public sealed partial class CloneableRandomAccessStream :
    IRandomAccessStream,
    IAsyncDisposable
{
    private readonly SharedSeekableStream shared;
    private readonly SeekableStreamView view;
    private readonly bool ownsShared;
    private bool disposed;

    public CloneableRandomAccessStream(Stream stream)
    {
        shared = new SharedSeekableStream(stream);
        view = shared.CreateView();
        ownsShared = true;
    }

    private CloneableRandomAccessStream(
        SharedSeekableStream shared,
        SeekableStreamView view)
    {
        this.shared = shared;
        this.view = view;
    }

    public bool CanRead => true;

    public MediaReadDiagnostics ReadDiagnostics => shared.ReadDiagnostics;

    public bool CanWrite => false;

    public ulong Position => checked((ulong)view.Position);

    public ulong Size
    {
        get => checked((ulong)view.Length);
        set => throw new NotSupportedException("Torrent medya akışı salt okunurdur.");
    }

    public IRandomAccessStream CloneStream()
    {
        ThrowIfDisposed();
        return new CloneableRandomAccessStream(shared, shared.CreateView());
    }

    public IInputStream GetInputStreamAt(ulong position)
    {
        ThrowIfDisposed();
        return new CloneableRandomAccessStream(
            shared,
            shared.CreateView(ToPosition(position)));
    }

    public IOutputStream GetOutputStreamAt(ulong position)
    {
        throw new NotSupportedException("Torrent medya akışı salt okunurdur.");
    }

    public void Seek(ulong position)
    {
        ThrowIfDisposed();
        view.Seek(ToPosition(position));
    }

    public IAsyncOperationWithProgress<IBuffer, uint> ReadAsync(
        IBuffer buffer,
        uint count,
        InputStreamOptions options)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ThrowIfDisposed();

        return AsyncInfo.Run<IBuffer, uint>(
            (cancellationToken, progress) =>
                ReadCoreAsync(buffer, count, options, cancellationToken, progress));
    }

    public IAsyncOperation<bool> FlushAsync()
    {
        throw new NotSupportedException("Torrent medya akışı salt okunurdur.");
    }

    public IAsyncOperationWithProgress<uint, uint> WriteAsync(IBuffer buffer)
    {
        throw new NotSupportedException("Torrent medya akışı salt okunurdur.");
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        view.Dispose();
        if (ownsShared)
            shared.RequestDisposal();
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        if (ownsShared)
            await shared.WaitForDisposalAsync().ConfigureAwait(false);
    }

    private async Task<IBuffer> ReadCoreAsync(
        IBuffer destination,
        uint requestedCount,
        InputStreamOptions options,
        CancellationToken cancellationToken,
        IProgress<uint> progress)
    {
        uint capacity = destination.Capacity;
        int targetCount = checked((int)Math.Min(requestedCount, capacity));
        if (targetCount == 0)
        {
            destination.Length = 0;
            return destination;
        }

        if (TryCreateDirectBufferMemory(
                destination,
                targetCount,
                out UnmanagedBufferMemoryManager? directMemory))
        {
            UnmanagedBufferMemoryManager targetMemory = directMemory!;
            using (targetMemory)
            {
                int directRead = await ReadIntoAsync(
                    targetMemory.Memory,
                    targetCount,
                    options,
                    cancellationToken,
                    progress).ConfigureAwait(false);
                destination.Length = checked((uint)directRead);
                return destination;
            }
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(targetCount);
        try
        {
            int totalRead = await ReadIntoAsync(
                rented,
                targetCount,
                options,
                cancellationToken,
                progress).ConfigureAwait(false);

            using Stream destinationStream = destination.AsStream();
            destinationStream.Position = 0;
            await destinationStream.WriteAsync(
                rented.AsMemory(0, totalRead),
                cancellationToken).ConfigureAwait(false);
            destination.Length = checked((uint)totalRead);
            return destination;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private async Task<int> ReadIntoAsync(
        Memory<byte> destination,
        int targetCount,
        InputStreamOptions options,
        CancellationToken cancellationToken,
        IProgress<uint> progress)
    {
        int totalRead = 0;
        do
        {
            int read = await view.ReadAsync(
                destination.Slice(totalRead, targetCount - totalRead),
                cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;

            totalRead += read;
            progress.Report(checked((uint)totalRead));
        }
        // InputStreamOptions is a flags enum: Partial|ReadAhead is still partial.
        while (totalRead < targetCount && (options & InputStreamOptions.Partial) == 0);

        return totalRead;
    }

    private static bool TryCreateDirectBufferMemory(
        IBuffer buffer,
        int length,
        out UnmanagedBufferMemoryManager? memoryManager)
    {
        try
        {
            unsafe
            {
                var byteAccess = (IBufferByteAccess)buffer;
                byte* pointer;
                byteAccess.Buffer(&pointer);
                if (pointer is null)
                {
                    memoryManager = null;
                    return false;
                }

                memoryManager = new UnmanagedBufferMemoryManager(
                    (IntPtr)pointer,
                    length);
                return true;
            }
        }
        catch (Exception error) when (
            error is InvalidCastException or COMException or NotSupportedException)
        {
            memoryManager = null;
            return false;
        }
    }

    private long ToPosition(ulong position)
    {
        return position > checked((ulong)view.Length)
            ? view.Length
            : checked((long)position);
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
    }

    [ComImport]
    [Guid("905A0FEF-BC53-11DF-8C49-001E4FC686DA")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private unsafe interface IBufferByteAccess
    {
        void Buffer(byte** value);
    }

    private sealed unsafe class UnmanagedBufferMemoryManager : MemoryManager<byte>
    {
        private readonly IntPtr pointer;
        private readonly int length;

        public UnmanagedBufferMemoryManager(IntPtr pointer, int length)
        {
            this.pointer = pointer;
            this.length = length;
        }

        public override Span<byte> GetSpan() => new(pointer.ToPointer(), length);

        public override MemoryHandle Pin(int elementIndex = 0)
        {
            if ((uint)elementIndex > (uint)length)
                throw new ArgumentOutOfRangeException(nameof(elementIndex));
            return new MemoryHandle((byte*)pointer.ToPointer() + elementIndex);
        }

        public override void Unpin()
        {
        }

        protected override void Dispose(bool disposing)
        {
        }
    }
}
