using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Playback;

namespace Stremio.Torrents;

// These are verified reads through the normal stream, not a separate download
// path. The decoder can still request any index/cue range after handoff.
internal static class TorrentStartupProbe
{
    internal const int ProbeBytes = 64 * 1024;
    internal const int MaximumFrontIndexBytes = 1024 * 1024;

    internal static async Task PrepareAsync(IPositionedMediaStream stream, string filePath, long fileLength,
        Func<ValueTask> tailRequested, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(fileLength);
        token.ThrowIfCancellationRequested();
        var head = new byte[(int)Math.Min(ProbeBytes, fileLength)];
        if (head.Length == 0) return;
        await ReadExactlyAsync(stream, 0, head, token).ConfigureAwait(false);

        // MKV opens from its EBML/segment headers. Loading cues near EOF is a
        // decoder demand, so a slow tail must not hold the initial head hostage.
        // For MP4, a bounded, proven front moov can be completed without seeking
        // to EOF. Unknown/truncated headers retain the legacy tail fallback.
        string extension = Path.GetExtension(filePath);
        if (head.Length == fileLength || string.Equals(extension, ".mkv", StringComparison.OrdinalIgnoreCase))
            return;
        if (string.Equals(extension, ".mp4", StringComparison.OrdinalIgnoreCase) &&
            TryGetFrontMoovEnd(head, fileLength, out int indexEnd))
        {
            if (indexEnd > head.Length)
            {
                var remainder = new byte[indexEnd - head.Length];
                await ReadExactlyAsync(stream, head.Length, remainder, token).ConfigureAwait(false);
            }
            return;
        }

        token.ThrowIfCancellationRequested();
        await tailRequested().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        await ReadExactlyAsync(stream, fileLength - head.Length, head, token).ConfigureAwait(false);
        // A speculative EOF read must not become the decoder's forward frontier.
        // Re-anchor through the already verified, pinned head without a seek epoch.
        await ReadExactlyAsync(stream, 0, head, token).ConfigureAwait(false);
    }

    private static async Task ReadExactlyAsync(IPositionedMediaStream stream, long offset, Memory<byte> buffer,
        CancellationToken token)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            token.ThrowIfCancellationRequested();
            int count = await stream.ReadAtAsync(offset + read, buffer[read..], token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (count <= 0 || count > buffer.Length - read)
                throw new EndOfStreamException("Torrent startup probe returned an invalid byte count before EOF.");
            read += count;
        }
    }

    private static bool TryGetFrontMoovEnd(ReadOnlySpan<byte> head, long fileLength, out int indexEnd)
    {
        indexEnd = 0;
        bool fileTypeSeen = false;
        int offset = 0;
        while (head.Length - offset >= 8)
        {
            ReadOnlySpan<byte> box = head[offset..];
            ulong size = BinaryPrimitives.ReadUInt32BigEndian(box);
            int headerBytes = 8;
            if (size == 1)
            {
                if (box.Length < 16) return false;
                size = BinaryPrimitives.ReadUInt64BigEndian(box[8..]);
                headerBytes = 16;
            }
            // Size zero extends to EOF; sizes that escape the declared file are
            // malformed. Neither permits speculative forward allocation/reads.
            if (size < (ulong)headerBytes || size > (ulong)(fileLength - offset)) return false;
            ReadOnlySpan<byte> type = box.Slice(4, 4);
            if (type.SequenceEqual("mdat"u8) || type.SequenceEqual("moof"u8)) return false;
            if (type.SequenceEqual("moov"u8))
            {
                ulong end = (ulong)offset + size;
                if (!fileTypeSeen || size == (ulong)headerBytes || end > MaximumFrontIndexBytes) return false;
                indexEnd = (int)end;
                return true;
            }
            // Only a moov with a header already in the verified head may extend
            // the probe. Do not chase arbitrary boxes to discover a later index.
            if (size > (ulong)box.Length) return false;
            if (type.SequenceEqual("ftyp"u8))
            {
                if (size < (ulong)(headerBytes + 8) || (size - (ulong)headerBytes - 8) % 4 != 0) return false;
                fileTypeSeen = true;
            }
            offset += (int)size; // Bounded by the remaining head bytes above.
        }
        return false;
    }
}
