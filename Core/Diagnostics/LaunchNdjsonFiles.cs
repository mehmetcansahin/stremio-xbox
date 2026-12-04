using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Diagnostics;

/// <summary>
/// NDJSON files that keep many launches. Each writer (one per launch) writes
/// <c>{prefix}-{yyyyMMddTHHmmssZ}-{launch}-{part:D3}.ndjson</c>, so names sort
/// by launch start and a puller can tell launches apart, and starts a new part
/// when the current one would pass <c>fileLimitBytes</c>. Opening never
/// truncates an earlier launch. Before a part opens, the oldest files go until
/// the directory, with the new part at its limit, fits <c>totalLimitBytes</c>
/// and <c>maxFiles</c>. A launch keeps at most half of the total by dropping
/// its own oldest parts, never its first part (log-open and startup), so one
/// noisy launch cannot push every earlier launch out. Files with the prefix
/// that do not parse (the old fixed ring) count as the oldest. Not
/// thread-safe; one background writer owns an instance.
/// </summary>
public sealed class LaunchNdjsonFiles : IAsyncDisposable
{
    private const string Extension = ".ndjson";
    private const string StampFormat = "yyyyMMdd'T'HHmmss'Z'";
    private const int StampLength = 16;
    private static readonly byte[] NewLine = [10];
    private readonly string directory;
    private readonly string prefix;
    private readonly string stamp;
    private readonly string launch;
    private readonly long fileLimitBytes;
    private readonly long totalLimitBytes;
    private readonly int maxFiles;
    private FileStream? file;
    private int part, nextPart;

    public LaunchNdjsonFiles(string directory, string prefix, string launchId, DateTimeOffset launchStartedUtc,
        long fileLimitBytes, long totalLimitBytes, int maxFiles)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        ArgumentException.ThrowIfNullOrWhiteSpace(launchId);
        ArgumentOutOfRangeException.ThrowIfLessThan(fileLimitBytes, 2);
        // A launch's first part plus its current part must fit in its half.
        ArgumentOutOfRangeException.ThrowIfLessThan(totalLimitBytes, 4 * fileLimitBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxFiles, 2);
        this.directory = directory;
        this.prefix = prefix;
        stamp = launchStartedUtc.UtcDateTime.ToString(StampFormat, CultureInfo.InvariantCulture);
        launch = SafeName(launchId);
        this.fileLimitBytes = fileLimitBytes;
        this.totalLimitBytes = totalLimitBytes;
        this.maxFiles = maxFiles;
    }

    public long LaunchLimitBytes => totalLimitBytes / 2;

    public string PathFor(int filePart) => Path.Combine(directory,
        prefix + "-" + stamp + "-" + launch + "-" + filePart.ToString("D3", CultureInfo.InvariantCulture) + Extension);

    /// <summary>
    /// Appends one line and its newline. Returns false, writing nothing, for
    /// a line that could never fit in one file. Throws when no part can be
    /// opened, including when no room can be made because a puller holds the
    /// old files; the next call retries the same part.
    /// </summary>
    public async ValueTask<bool> AppendAsync(ReadOnlyMemory<byte> line, CancellationToken cancellationToken = default)
    {
        if (line.Length + 1L > fileLimitBytes)
            return false;
        if (file is not null && file.Length + line.Length + 1 > fileLimitBytes)
        {
            FileStream full = file;
            file = null;
            await full.DisposeAsync().ConfigureAwait(false);
        }
        if (file is null)
            Open();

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

    private void Open()
    {
        Directory.CreateDirectory(directory);
        MakeRoom();
        file = new FileStream(PathFor(nextPart), FileMode.Create, FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
        part = nextPart++;
    }

    private void MakeRoom()
    {
        List<StoredFile> stored = Scan();
        stored.Sort(StoredFile.OldestFirst);
        long total = 0, own = 0;
        int count = stored.Count, firstOwn = -1;
        for (int index = 0; index < stored.Count; index++)
        {
            total += stored[index].Length;
            if (stored[index].Own)
            {
                own += stored[index].Length;
                if (firstOwn < 0)
                    firstOwn = index;
            }
        }

        for (int index = 0; index < stored.Count && own + fileLimitBytes > LaunchLimitBytes; index++)
        {
            if (stored[index].Own && index != firstOwn && TryDelete(stored, index))
            {
                own -= stored[index].Length;
                total -= stored[index].Length;
                count--;
            }
        }
        // Earlier launches oldest first, then this launch's own earlier parts.
        foreach (bool ownPass in new[] { false, true })
        {
            for (int index = 0; index < stored.Count && !Fits(total, count); index++)
            {
                if (stored[index].Own == ownPass && index != firstOwn && TryDelete(stored, index))
                {
                    total -= stored[index].Length;
                    count--;
                }
            }
        }

        if (!Fits(total, count))
            throw new IOException("No room for a new diagnostics file in " + directory + ".");
    }

    private bool Fits(long total, int count) =>
        total + fileLimitBytes <= totalLimitBytes && count + 1 <= maxFiles;

    private static bool TryDelete(List<StoredFile> stored, int index)
    {
        if (stored[index].Deleted)
            return false;
        try
        {
            File.Delete(stored[index].Path);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        stored[index] = stored[index] with { Deleted = true };
        return true;
    }

    private List<StoredFile> Scan()
    {
        var stored = new List<StoredFile>();
        string head = prefix + "-";
        foreach (FileInfo info in new DirectoryInfo(directory).EnumerateFiles(head + "*" + Extension))
        {
            string name = info.Name;
            if (!name.StartsWith(head, StringComparison.Ordinal) ||
                !name.EndsWith(Extension, StringComparison.Ordinal))
                continue;

            if (TryParse(name[head.Length..^Extension.Length],
                    out string fileStamp, out string fileLaunch, out int filePart))
            {
                stored.Add(new StoredFile(info.FullName, info.Length, fileStamp, fileLaunch, filePart,
                    info.LastWriteTimeUtc, Own: fileStamp == stamp && fileLaunch == launch));
            }
            else
            {
                stored.Add(new StoredFile(info.FullName, info.Length, null, null, 0,
                    info.LastWriteTimeUtc, Own: false));
            }
        }
        return stored;
    }

    // "{stamp}-{launch}-{part}"; the launch itself may contain '-'.
    private static bool TryParse(string key, out string fileStamp, out string fileLaunch, out int filePart)
    {
        fileStamp = fileLaunch = "";
        filePart = 0;
        int lastDash = key.LastIndexOf('-');
        if (key.Length <= StampLength || key[StampLength] != '-' || lastDash <= StampLength + 1)
            return false;
        if (!DateTime.TryParseExact(key[..StampLength], StampFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out _) ||
            !int.TryParse(key[(lastDash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out filePart))
            return false;
        fileStamp = key[..StampLength];
        fileLaunch = key[(StampLength + 1)..lastDash];
        return true;
    }

    private static string SafeName(string value)
    {
        var name = new char[value.Length];
        for (int index = 0; index < value.Length; index++)
        {
            char current = value[index];
            name[index] = char.IsAsciiLetterOrDigit(current) || current == '-' ? current : '_';
        }
        return new string(name);
    }

    private readonly record struct StoredFile(string Path, long Length, string? Stamp, string? Launch, int Part,
        DateTime LastWriteUtc, bool Own, bool Deleted = false)
    {
        // Unparsed files (the old fixed ring) first, by write time; then by
        // launch start, launch and part.
        public static int OldestFirst(StoredFile left, StoredFile right)
        {
            if (left.Stamp is null || right.Stamp is null)
            {
                if (left.Stamp is not null)
                    return 1;
                if (right.Stamp is not null)
                    return -1;
                return left.LastWriteUtc.CompareTo(right.LastWriteUtc);
            }

            int order = string.CompareOrdinal(left.Stamp, right.Stamp);
            if (order == 0)
                order = string.CompareOrdinal(left.Launch, right.Launch);
            return order != 0 ? order : left.Part.CompareTo(right.Part);
        }
    }
}
