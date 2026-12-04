using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Stremio.Torrents;

public sealed record TorrentFileDescriptor(int Index, string Path, long Length, long OffsetInTorrent, bool IsPad = false);

/// <summary>
/// Engine-neutral, bounded metadata and exact info-dictionary identity. Native
/// libtorrent additionally validates the metainfo before opening any payload.
/// </summary>
public sealed class TorrentDescriptor
{
    public const int MaximumMetadataBytes = StrictBencodeReader.MaximumBytes;
    private const int MaximumFiles = 16384;
    public InfoHashes InfoHashes { get; }
    public string Name { get; }
    public int PieceLength { get; }
    public bool IsPrivate { get; }
    public IReadOnlyList<TorrentFileDescriptor> Files { get; }
    public ReadOnlyMemory<byte> RawBytes { get; }
    public long Size { get; }
    public bool HasCompletePieceLayers { get; }

    private TorrentDescriptor(InfoHashes hashes, string name, int pieceLength, bool isPrivate,
        IReadOnlyList<TorrentFileDescriptor> files, ReadOnlyMemory<byte> bytes, bool hasCompletePieceLayers)
    {
        InfoHashes = hashes; Name = name; PieceLength = pieceLength; IsPrivate = isPrivate;
        Files = files; RawBytes = bytes; Size = files.Count == 0 ? 0 : checked(files[^1].OffsetInTorrent + files[^1].Length);
        HasCompletePieceLayers = hasCompletePieceLayers;
    }

    public static TorrentDescriptor Load(byte[] metadata) => Load(metadata.AsSpan());
    public static TorrentDescriptor Load(ReadOnlySpan<byte> metadata)
    {
        if (metadata.IsEmpty || metadata.Length > MaximumMetadataBytes) throw new FormatException("Torrent metadata exceeds its byte limit.");
        byte[] owned = metadata.ToArray();
        try { return Parse(owned); }
        catch (OverflowException error) { throw new FormatException("Torrent geometry overflows its bounds.", error); }
    }

    private static TorrentDescriptor Parse(byte[] owned)
    {
        BencodeNode root = new StrictBencodeReader(owned).Read();
        BencodeNode info = root.Require("info");
        info.Map();
        long version = info.Get("meta version")?.Number() ?? 1;
        if (version != 1 && version != 2 || info.Get("meta version") is not null && version == 1)
            throw new FormatException("Unsupported torrent metadata version.");
        bool v2 = version == 2;
        bool v1 = info.Get("pieces") is not null;
        if (!v1 && !v2) throw new FormatException("Missing piece hashes.");
        string name = PathComponent((info.Get("name.utf-8") ?? info.Require("name")).Text());
        long pieceLength = info.Require("piece length").Number();
        if (pieceLength <= 0 || pieceLength > int.MaxValue || v2 && (pieceLength < 16384 || (pieceLength & (pieceLength - 1)) != 0))
            throw new FormatException("Invalid piece length.");
        long privateValue = info.Get("private")?.Number() ?? 0;
        if (privateValue is not (0 or 1)) throw new FormatException("Invalid private flag.");
        List<TorrentFileDescriptor>? v1Files = v1 ? ParseV1(info, name) : null;
        bool completePieceLayers = true;
        List<TorrentFileDescriptor>? v2Files = v2 ? ParseV2(info, root, (int)pieceLength, out completePieceLayers) : null;
        if (!v2 && info.Get("file tree") is not null) throw new FormatException("File tree requires meta version 2.");
        if (v1)
        {
            long size = v1Files!.Sum(file => file.Length);
            long count = size / pieceLength + (size % pieceLength == 0 ? 0 : 1);
            if (info.Require("pieces").Data().Length != checked(count * 20)) throw new FormatException("Piece hash count does not match file sizes.");
        }
        if (v1 && v2)
        {
            ValidateHybridLayout(v1Files!, v2Files!);
        }
        // libtorrent's v2 single-file layout takes its display name directly
        // from the sole top-level file-tree leaf. The info name is advisory in
        // this shape, but its exact bytes remain part of the info hash below.
        if (v2 && info.Get("files") is null && info.Require("file tree").Map() is { Count: 1 } tree &&
            tree.First().Value.Get("") is not null)
            name = v2Files![0].Path;
        ReadOnlySpan<byte> encodedInfo = owned.AsSpan(info.Start, info.End - info.Start);
        var hashes = new InfoHashes(v1 ? new InfoHash(SHA1.HashData(encodedInfo)) : null,
            v2 ? new InfoHash(SHA256.HashData(encodedInfo)) : null);
        return new(hashes, name, (int)pieceLength, privateValue == 1, (v2Files ?? v1Files!).AsReadOnly(), owned, completePieceLayers);
    }

    private static List<TorrentFileDescriptor> ParseV1(BencodeNode info, string name)
    {
        var files = new List<TorrentFileDescriptor>();
        long offset = 0;
        BencodeNode? list = info.Get("files"), length = info.Get("length");
        if ((list is null) == (length is null)) throw new FormatException("Specify either files or length.");
        if (list is null) AddFile(files, name, length!.Number(), ref offset, false);
        else
        {
            foreach (BencodeNode file in list.Items())
            {
                List<BencodeNode> components = (file.Get("path.utf-8") ?? file.Require("path")).Items();
                if (components.Count == 0 || components.Count > 64) throw new FormatException("Invalid file path depth.");
                string path = string.Join("/", components.Select(component => PathComponent(component.Text())));
                string attributes = file.Get("attr")?.Text() ?? string.Empty;
                if (attributes.Contains('l')) throw new FormatException("Torrent symlinks are unsupported.");
                AddFile(files, path, file.Require("length").Number(), ref offset, attributes.Contains('p'));
            }
        }
        ValidateDistinctPaths(files);
        if (files.Count == 0) throw new FormatException("Torrent contains no files.");
        return files;
    }

    private static List<TorrentFileDescriptor> ParseV2(BencodeNode info, BencodeNode root, int pieceLength, out bool completePieceLayers)
    {
        var files = new List<TorrentFileDescriptor>();
        long offset = 0;
        bool complete = true;
        var expectedLayers = new HashSet<string>(StringComparer.Ordinal);
        BencodeNode tree = info.Require("file tree");
        if (tree.Get("") is not null) throw new FormatException("The file tree root cannot be a file.");
        Walk(tree, string.Empty, 0);
        if (files.Count == 0) throw new FormatException("Torrent contains no files.");
        ValidateDistinctPaths(files);
        if (root.Get("piece layers") is { } layers)
            foreach (string key in layers.Map().Keys)
                if (!expectedLayers.Contains(key)) throw new FormatException("Unknown v2 piece layer entry.");
        completePieceLayers = complete;
        return files;

        void Walk(BencodeNode node, string prefix, int depth)
        {
            if (depth > 64) throw new FormatException("File tree exceeds its depth limit.");
            BencodeNode? leaf = node.Get("");
            if (leaf is not null)
            {
                if (node.Map().Count != 1 || prefix.Length == 0) throw new FormatException("A file tree node cannot be both file and directory.");
                string attributes = leaf.Get("attr")?.Text() ?? string.Empty;
                if (attributes.Contains('p') || attributes.Contains('l')) throw new FormatException("Invalid v2 pad file or unsupported symlink.");
                long length = leaf.Require("length").Number();
                if (length > 0)
                {
                    ReadOnlyMemory<byte> hash = leaf.Require("pieces root").Data();
                    if (hash.Length != 32 || hash.Span.IndexOfAnyExcept((byte)0) < 0) throw new FormatException("Invalid pieces root.");
                    if (length > pieceLength) expectedLayers.Add(Encoding.Latin1.GetString(hash.Span));
                    complete &= ValidatePieceLayer(root, hash, length, pieceLength);
                }
                else if (leaf.Get("pieces root") is not null) throw new FormatException("Empty files must not have a pieces root.");
                AddFile(files, prefix, length, ref offset, false);
                long remainder = offset % pieceLength;
                if (remainder != 0)
                {
                    long padding = pieceLength - remainder;
                    AddFile(files, ".pad/" + padding, padding, ref offset, true);
                }
                return;
            }
            if (node.Map().Count == 0) throw new FormatException("Empty file tree directory.");
            foreach ((string encodedName, BencodeNode child) in node.Map())
            {
                string component;
                try { component = new UTF8Encoding(false, true).GetString(Encoding.Latin1.GetBytes(encodedName)); }
                catch (DecoderFallbackException error) { throw new FormatException("Invalid UTF-8 file tree path.", error); }
                component = PathComponent(component);
                Walk(child, prefix.Length == 0 ? component : prefix + "/" + component, depth + 1);
            }
        }
    }

    private static bool ValidatePieceLayer(BencodeNode root, ReadOnlyMemory<byte> piecesRoot, long length, int pieceLength)
    {
        if (length <= pieceLength) return true;
        // BEP9 transfers the info dictionary before v2 piece layers are known.
        // Retain that state explicitly; native libtorrent obtains missing proofs.
        BencodeNode? layerNode = root.Get("piece layers")?.Get(Encoding.Latin1.GetString(piecesRoot.Span));
        if (layerNode is null) return false;
        ReadOnlyMemory<byte> layer = layerNode.Data();
        long count = length / pieceLength + (length % pieceLength == 0 ? 0 : 1);
        if (layer.Length != checked(count * 32)) throw new FormatException("Incorrect v2 piece layer length.");
        // Missing leaves are zero hashes at the 16KiB block level. Build the
        // corresponding zero subtree for this torrent's piece length.
        byte[] zero = new byte[32];
        Span<byte> pair = stackalloc byte[64];
        for (int blocks = pieceLength / 16384; blocks > 1; blocks >>= 1)
        {
            zero.CopyTo(pair); zero.CopyTo(pair[32..]); zero = SHA256.HashData(pair);
        }
        int nodes = 1;
        while (nodes < count) nodes = checked(nodes * 2);
        byte[] tree = new byte[checked(nodes * 32)];
        layer.Span.CopyTo(tree);
        for (int i = (int)count; i < nodes; i++) zero.CopyTo(tree.AsSpan(i * 32));
        while (nodes > 1)
        {
            for (int i = 0; i < nodes / 2; i++) SHA256.HashData(tree.AsSpan(i * 64, 64), tree.AsSpan(i * 32, 32));
            nodes /= 2;
        }
        if (!tree.AsSpan(0, 32).SequenceEqual(piecesRoot.Span)) throw new FormatException("V2 piece layer does not match its info-hashed root.");
        return true;
    }

    private static void AddFile(List<TorrentFileDescriptor> files, string path, long length, ref long offset, bool pad)
    {
        if (length < 0 || files.Count >= MaximumFiles) throw new FormatException("Invalid length or too many torrent files.");
        files.Add(new(files.Count, path, length, offset, pad));
        offset = checked(offset + length);
    }

    private static void ValidateHybridLayout(List<TorrentFileDescriptor> first, List<TorrentFileDescriptor> second)
    {
        // Older hybrid creators omitted the final alignment pad. Like libtorrent,
        // remove just that pad when it is the single extra v2 file-table entry.
        if (second.Count == first.Count + 1)
        {
            int lastData = second.FindLastIndex(file => file.Length != 0);
            if (lastData >= 0 && second[lastData].IsPad)
            {
                long end = second[lastData].OffsetInTorrent;
                second.RemoveAt(lastData);
                for (int i = lastData; i < second.Count; i++) second[i] = second[i] with { Index = i, OffsetInTorrent = end };
            }
        }
        if (first.Count != second.Count || first.Sum(file => file.Length) != second.Sum(file => file.Length))
            throw new FormatException("Hybrid torrent v1/v2 file table size differs.");
        for (int i = 0; i < first.Count; i++)
        {
            TorrentFileDescriptor a = first[i], b = second[i];
            bool firstRelevant = !a.IsPad && a.Length > 0, secondRelevant = !b.IsPad && b.Length > 0;
            // Empty files and padding can share an index without payload data.
            // Every actual file must agree in index, path, length, and offset.
            if (firstRelevant != secondRelevant || firstRelevant &&
                (a.Path != b.Path || a.Length != b.Length || a.OffsetInTorrent != b.OffsetInTorrent))
                throw new FormatException("Hybrid torrent v1/v2 file geometry differs.");
        }
    }

    private static void ValidateDistinctPaths(IEnumerable<TorrentFileDescriptor> files)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (TorrentFileDescriptor file in files.Where(file => !file.IsPad))
            if (!paths.Add(file.Path)) throw new FormatException("Duplicate torrent path.");
        foreach (string path in paths)
            for (int separator = path.IndexOf('/'); separator >= 0; separator = path.IndexOf('/', separator + 1))
                if (paths.Contains(path[..separator])) throw new FormatException("A torrent path is both file and directory.");
    }
    private static string PathComponent(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value is "." or ".." || value.Length > 255 ||
            value.Any(character => char.IsControl(character) || character is '/' or '\\' or ':' or '"' or '<' or '>' or '|' or '?' or '*') ||
            value.EndsWith('.') || value.EndsWith(' ')) throw new FormatException("Unsafe torrent path component.");
        string stem = value.Split('.')[0].ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || stem.Length == 4 &&
            (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && stem[3] is >= '1' and <= '9')
            throw new FormatException("Reserved torrent path component.");
        return value;
    }

    /// <summary>Bind native file indices only after verifying identity and file geometry.</summary>
    public TorrentDescriptor ValidateNativeMetadata(JsonElement native)
    {
        try
        {
            string? v1 = native.TryGetProperty("infoHashV1", out JsonElement first) ? first.GetString() : null;
            string? v2 = native.TryGetProperty("infoHashV2", out JsonElement second) ? second.GetString() : null;
            var hashes = new InfoHashes(string.IsNullOrEmpty(v1) ? null : InfoHash.FromHex(v1), string.IsNullOrEmpty(v2) ? null : InfoHash.FromHex(v2));
            if (!native.GetProperty("ready").GetBoolean() || hashes != InfoHashes || native.GetProperty("name").GetString() != Name ||
                native.GetProperty("pieceLength").GetInt32() != PieceLength || native.GetProperty("isPrivate").GetBoolean() != IsPrivate)
                throw new FormatException("Native torrent identity differs from verified metadata.");
            var files = new List<TorrentFileDescriptor>();
            long offset = 0;
            foreach (JsonElement file in native.GetProperty("files").EnumerateArray())
            {
                int index = file.GetProperty("index").GetInt32();
                long length = file.GetProperty("length").GetInt64(), nativeOffset = file.GetProperty("offset").GetInt64();
                bool pad = file.GetProperty("pad").GetBoolean();
                string path = (file.GetProperty("path").GetString() ?? throw new FormatException("Missing native path.")).Replace('\\', '/');
                if (path.StartsWith(Name + "/", StringComparison.Ordinal)) path = path[(Name.Length + 1)..];
                if (index != files.Count || nativeOffset != offset || pad && length <= 0)
                    throw new FormatException("Invalid native file index or padding geometry.");
                foreach (string component in path.Split('/')) PathComponent(component);
                AddFile(files, path, length, ref offset, pad);
            }
            if (Files.Count != files.Count || Files.Where((file, index) => file.IsPad != files[index].IsPad ||
                !file.IsPad && file.Path != files[index].Path || file.Length != files[index].Length ||
                file.OffsetInTorrent != files[index].OffsetInTorrent).Any())
                throw new FormatException("Native file table differs from verified metadata.");
            ValidateDistinctPaths(files);
            return new(InfoHashes, Name, PieceLength, IsPrivate, files.AsReadOnly(), RawBytes, HasCompletePieceLayers);
        }
        catch (Exception error) when (error is InvalidOperationException or KeyNotFoundException or OverflowException or ArgumentException)
        { throw new FormatException("Malformed native torrent metadata.", error); }
    }
}
