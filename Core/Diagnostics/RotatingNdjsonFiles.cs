using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Diagnostics;

/// <summary>
/// A fixed ring of NDJSON files, <c>{prefix}-{index}.ndjson</c>. Disk use
/// never exceeds <c>fileCount * fileLimitBytes</c>, and at least
/// <c>fileCount - 1</c> full files of history survive each switch. A new
/// writer starts after the most recently written file, so the previous
/// launch's newest lines (the ones before a crash or freeze) are overwritten
/// last. Not thread-safe; one background writer owns an instance.
/// </summary>
public sealed class RotatingNdjsonFiles : IAsyncDisposable
{
    private static readonly byte[] NewLine = [10];
    private readonly string directory;
    private readonly string prefix;
    private readonly int fileCount;
    private readonly long fileLimitBytes;
    private FileStream? file;
    private int index = -1;

    public RotatingNdjsonFiles(string directory, string prefix, int fileCount, long fileLimitBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        ArgumentOutOfRangeException.ThrowIfLessThan(fileCount, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(fileLimitBytes, 2);
        this.directory = directory;
        this.prefix = prefix;
        this.fileCount = fileCount;
        this.fileLimitBytes = fileLimitBytes;
    }

    public string PathFor(int fileIndex) => Path.Combine(directory,
        prefix + "-" + fileIndex.ToString(CultureInfo.InvariantCulture) + ".ndjson");

    /// <summary>
    /// Appends one line and its newline. Returns false, writing nothing, for
    /// a line that could never fit in one file.
    /// </summary>
    public async ValueTask<bool> AppendAsync(ReadOnlyMemory<byte> line, CancellationToken cancellationToken = default)
    {
        if (line.Length + 1L > fileLimitBytes)
            return false;
        if (file is null)
            Open(index < 0 ? FirstIndex() : index);
        else if (file.Length + line.Length + 1 > fileLimitBytes)
        {
            await file.DisposeAsync().ConfigureAwait(false);
            file = null;
            Open((index + 1) % fileCount);
        }

        await file!.WriteAsync(line, cancellationToken).ConfigureAwait(false);
        await file.WriteAsync(NewLine, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        if (file is not null)
            await file.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        FileStream? current = file;
        file = null;
        if (current is not null)
            await current.DisposeAsync().ConfigureAwait(false);
    }

    private void Open(int fileIndex)
    {
        Directory.CreateDirectory(directory);
        // Set the index first: if the open fails, the next attempt retries
        // this file instead of rescanning and skipping ahead.
        index = fileIndex;
        file = new FileStream(PathFor(fileIndex), FileMode.Create, FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
    }

    private int FirstIndex()
    {
        int newest = -1;
        DateTime newestWrite = DateTime.MinValue;
        for (int candidate = 0; candidate < fileCount; candidate++)
        {
            var info = new FileInfo(PathFor(candidate));
            if (info.Exists && info.LastWriteTimeUtc >= newestWrite)
            {
                newest = candidate;
                newestWrite = info.LastWriteTimeUtc;
            }
        }

        return newest < 0 ? 0 : (newest + 1) % fileCount;
    }
}
