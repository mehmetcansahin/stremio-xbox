using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Stremio.Addons;

namespace Stremio.Library;

/// <summary>
/// C# port of stremio-core/stremio-watched-bitfield. The serialized form is
/// {anchor video id}:{anchor length}:{zlib/base64 bit field}.
/// </summary>
public sealed class StremioWatchedBitField
{
    // 524,288 videos. A larger field is not a real series and must not be
    // inflated into memory.
    private const int MaximumFieldBytes = 64 * 1024;

    private readonly IReadOnlyList<string> videoIds;
    private byte[] values;

    private StremioWatchedBitField(
        IReadOnlyList<string> videoIds,
        byte[] values)
    {
        this.videoIds = videoIds;
        this.values = values;
    }

    public static StremioWatchedBitField Create(IEnumerable<string> videoIds)
    {
        string[] ids = NormalizeIds(videoIds);
        return new StremioWatchedBitField(ids, new byte[ByteLength(ids.Length)]);
    }

    /// <summary>
    /// The field of a meta item's videos, in core's watched-field order
    /// (<see cref="StremioMetaVideoOrder.WatchedFieldIds"/>).
    /// </summary>
    public static StremioWatchedBitField ParseOrCreate(
        string? serialized,
        IReadOnlyList<AddonVideo> videos) =>
        ParseOrCreate(serialized, StremioMetaVideoOrder.WatchedFieldIds(videos));

    public static StremioWatchedBitField ParseOrCreate(
        string? serialized,
        IEnumerable<string> videoIds)
    {
        string[] ids = NormalizeIds(videoIds);
        if (string.IsNullOrWhiteSpace(serialized))
            return Create(ids);

        try
        {
            int payloadSeparator = serialized.LastIndexOf(':');
            int lengthSeparator = payloadSeparator <= 0
                ? -1
                : serialized.LastIndexOf(':', payloadSeparator - 1);
            if (lengthSeparator < 0 || payloadSeparator <= lengthSeparator + 1)
                return Create(ids);

            string anchorVideoId = serialized[..lengthSeparator];
            if (!int.TryParse(
                    serialized.AsSpan(
                        lengthSeparator + 1,
                        payloadSeparator - lengthSeparator - 1),
                    out int anchorLength) ||
                anchorLength < 1)
            {
                return Create(ids);
            }

            int anchorIndex = Array.IndexOf(ids, anchorVideoId);
            if (anchorIndex < 0)
                return Create(ids);

            byte[] compressed = Convert.FromBase64String(serialized[(payloadSeparator + 1)..]);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(MaximumFieldBytes + 1);
            try
            {
                int count;
                using (var input = new MemoryStream(compressed, writable: false))
                using (var zlib = new ZLibStream(input, CompressionMode.Decompress))
                {
                    count = zlib.ReadAtLeast(
                        buffer.AsSpan(0, MaximumFieldBytes + 1),
                        MaximumFieldBytes + 1,
                        throwOnEndOfStream: false);
                }
                if (count > MaximumFieldBytes)
                    return Create(ids);

                ReadOnlySpan<byte> previousValues = buffer.AsSpan(0, count);
                int offset = anchorLength - anchorIndex - 1;
                var resized = new byte[ByteLength(ids.Length)];
                for (int destination = 0; destination < ids.Length; destination++)
                {
                    int source = destination + offset;
                    if (source >= 0 && source < count * 8 &&
                        Get(previousValues, source))
                    {
                        Set(resized, destination, true);
                    }
                }

                return new StremioWatchedBitField(ids, resized);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (FormatException)
        {
            return Create(ids);
        }
        catch (InvalidDataException)
        {
            return Create(ids);
        }
    }

    public bool IsWatched(string videoId)
    {
        int index = FindVideo(videoId);
        return index >= 0 && Get(values, index);
    }

    public void SetWatched(string videoId, bool watched)
    {
        int index = FindVideo(videoId);
        if (index >= 0)
            Set(values, index, watched);
    }

    public string Serialize()
    {
        int lastWatched = -1;
        for (int index = videoIds.Count - 1; index >= 0; index--)
        {
            if (Get(values, index))
            {
                lastWatched = index;
                break;
            }
        }

        int anchorIndex = lastWatched >= 0 ? lastWatched : 0;
        string anchorVideo = videoIds.Count > anchorIndex
            ? videoIds[anchorIndex]
            : "undefined";
        string encoded;
        if (values.Length == 0)
        {
            // flate2 emits a complete empty zlib stream while .NET's
            // ZLibStream emits no bytes when nothing was written. Preserve
            // stremio-core's canonical empty WatchedField representation.
            encoded = "eJwDAAAAAAE=";
        }
        else
        {
            byte[] compressed;
            using (var output = new MemoryStream())
            {
                using (var zlib = new ZLibStream(
                    output,
                    CompressionLevel.Optimal,
                    leaveOpen: true))
                {
                    zlib.Write(values);
                }
                compressed = output.ToArray();
            }
            encoded = Convert.ToBase64String(compressed);
        }

        return $"{anchorVideo}:{anchorIndex + 1}:{encoded}";
    }

    private int FindVideo(string videoId)
    {
        for (int index = 0; index < videoIds.Count; index++)
        {
            if (string.Equals(videoIds[index], videoId, StringComparison.Ordinal))
                return index;
        }
        return -1;
    }

    private static string[] NormalizeIds(IEnumerable<string> videoIds)
    {
        ArgumentNullException.ThrowIfNull(videoIds);
        return videoIds.Where(id => !string.IsNullOrWhiteSpace(id)).ToArray();
    }

    private static int ByteLength(int bitLength) => (bitLength + 7) / 8;

    private static bool Get(ReadOnlySpan<byte> buffer, int index)
    {
        int byteIndex = index / 8;
        return byteIndex >= 0 && byteIndex < buffer.Length &&
            ((buffer[byteIndex] >> (index % 8)) & 1) != 0;
    }

    private static void Set(byte[] buffer, int index, bool value)
    {
        int byteIndex = index / 8;
        if (byteIndex < 0 || byteIndex >= buffer.Length)
            return;
        byte mask = (byte)(1 << (index % 8));
        if (value)
            buffer[byteIndex] |= mask;
        else
            buffer[byteIndex] &= (byte)~mask;
    }
}
