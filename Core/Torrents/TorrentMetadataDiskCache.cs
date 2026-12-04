using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Torrents;

/// <summary>Bounded, hash-verified metadata retained across application restarts.</summary>
public sealed class TorrentMetadataDiskCache
{
    public const int CapacityBytes = 32 * 1024 * 1024;
    public const int MaximumEntryBytes = 4 * 1024 * 1024;
    private const int MaximumEntries = 128;
    // Multiple sessions may share this directory during cancellation/cleanup.
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private readonly string directory;
    private readonly int capacityBytes;
    private readonly int maximumEntryBytes;

    public TorrentMetadataDiskCache(string directory,
        int capacityBytes = CapacityBytes, int maximumEntryBytes = MaximumEntryBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (capacityBytes <= 0 || maximumEntryBytes <= 0 || maximumEntryBytes > capacityBytes)
            throw new ArgumentOutOfRangeException(nameof(capacityBytes));
        this.directory = Path.GetFullPath(directory);
        this.capacityBytes = capacityBytes;
        this.maximumEntryBytes = maximumEntryBytes;
    }

    public async Task<ReadOnlyMemory<byte>?> TryReadAsync(InfoHashes hashes, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(hashes);
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            string path = EntryPath(hashes);
            byte[]? bytes = await ReadVerifiedAsync(path, hashes, token).ConfigureAwait(false);
            if (bytes is not null)
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            return bytes is null ? (ReadOnlyMemory<byte>?)null : new ReadOnlyMemory<byte>(bytes);
        }
        catch (Exception error) when (IsStorageFailure(error)) { return null; }
        finally { Gate.Release(); }
    }

    public async Task<bool> TryWriteAsync(InfoHashes hashes, ReadOnlyMemory<byte> metadata,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(hashes);
        token.ThrowIfCancellationRequested();
        if (metadata.IsEmpty || metadata.Length > maximumEntryBytes)
            return false;
        byte[] owned = metadata.ToArray();
        if (!Matches(owned, hashes))
            return false;
        await Gate.WaitAsync(token).ConfigureAwait(false);
        string? temporary = null;
        try
        {
            Directory.CreateDirectory(directory);
            string path = EntryPath(hashes);
            if (await ReadVerifiedAsync(path, hashes, token).ConfigureAwait(false) is not null)
            {
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
                return true;
            }
            // Reserve space before writing, including the temporary file.
            PruneCore(owned.Length, 1, token);
            temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            await File.WriteAllBytesAsync(temporary, owned, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (Exception error) when (IsStorageFailure(error)) { return false; }
        finally
        {
            if (temporary is not null)
                TryDelete(temporary);
            Gate.Release();
        }
    }

    public async Task PruneAsync(CancellationToken token)
    {
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try { PruneCore(0, 0, token); }
        catch (Exception error) when (IsStorageFailure(error)) { }
        finally { Gate.Release(); }
    }

    private async Task<byte[]?> ReadVerifiedAsync(string path, InfoHashes hashes, CancellationToken token)
    {
        if (!File.Exists(path))
            return null;
        var file = new FileInfo(path);
        if (file.Length is <= 0 || file.Length > maximumEntryBytes ||
            (file.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            File.Delete(path);
            return null;
        }
        // The open handle's length is checked too; never allocate from unbounded disk input.
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length <= 0 || stream.Length > maximumEntryBytes)
            return null;
        byte[] bytes = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        if (Matches(bytes, hashes))
            return bytes;
        await stream.DisposeAsync().ConfigureAwait(false);
        File.Delete(path);
        return null;
    }

    private void PruneCore(int reservedBytes, int reservedEntries, CancellationToken token)
    {
        if (!Directory.Exists(directory))
            return;
        var files = new DirectoryInfo(directory).GetFiles();
        foreach (FileInfo file in files)
        {
            token.ThrowIfCancellationRequested();
            if (file.Extension != ".torrent" || file.Length <= 0 || file.Length > maximumEntryBytes ||
                (file.Attributes & FileAttributes.ReparsePoint) != 0)
                file.Delete();
        }
        files = new DirectoryInfo(directory).GetFiles("*.torrent")
            .OrderBy(file => file.LastWriteTimeUtc).ToArray();
        long bytes = files.Sum(file => file.Length);
        int count = files.Length;
        foreach (FileInfo file in files)
        {
            token.ThrowIfCancellationRequested();
            if (bytes + reservedBytes <= capacityBytes && count + reservedEntries <= MaximumEntries)
                break;
            long length = file.Length;
            file.Delete();
            bytes -= length;
            count--;
        }
    }

    private string EntryPath(InfoHashes hashes) => Path.Combine(directory,
        $"{hashes.V1?.ToHex() ?? "-"}_{hashes.V2?.ToHex() ?? "-"}.torrent");

    private static bool Matches(ReadOnlySpan<byte> bytes, InfoHashes expected)
    {
        try
        {
            return TorrentDescriptor.Load(bytes).InfoHashes.Matches(expected);
        }
        catch (Exception error) when (error is FormatException or ArgumentException)
        { return false; }
    }

    private static bool IsStorageFailure(Exception error) => error is IOException or UnauthorizedAccessException;
    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (IsStorageFailure(error)) { }
    }
}
