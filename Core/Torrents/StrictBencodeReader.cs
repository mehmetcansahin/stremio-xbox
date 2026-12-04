using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Stremio.Torrents;

internal sealed class BencodeNode
{
    internal int Start { get; init; }
    internal int End { get; set; }
    internal ReadOnlyMemory<byte>? Bytes { get; init; }
    internal long? Integer { get; init; }
    internal List<BencodeNode>? List { get; init; }
    // Latin-1 is a reversible key container, including binary piece-layer roots.
    internal Dictionary<string, BencodeNode>? Dictionary { get; init; }
    internal BencodeNode? Get(string key) => Map().GetValueOrDefault(key);
    internal BencodeNode Require(string key) => Get(key) ?? throw new FormatException($"Missing torrent field: {key}.");
    internal Dictionary<string, BencodeNode> Map() => Dictionary ?? throw new FormatException("Expected bencode dictionary.");
    internal List<BencodeNode> Items() => List ?? throw new FormatException("Expected bencode list.");
    internal ReadOnlyMemory<byte> Data() => Bytes ?? throw new FormatException("Expected bencode byte string.");
    internal long Number() => Integer ?? throw new FormatException("Expected bencode integer.");
    internal string Text()
    {
        try { return new UTF8Encoding(false, true).GetString(Data().Span); }
        catch (DecoderFallbackException error) { throw new FormatException("Invalid UTF-8 torrent text.", error); }
    }
}

/// <summary>Bounded structural reader which retains the original encoded info slice.</summary>
internal sealed class StrictBencodeReader
{
    internal const int MaximumBytes = 4 * 1024 * 1024;
    private const int MaximumDepth = 64;
    private const int MaximumTokens = 131072;
    private readonly byte[] data;
    private int position, tokens;
    internal StrictBencodeReader(byte[] data)
    {
        if (data.Length == 0 || data.Length > MaximumBytes) throw new FormatException("Torrent metadata exceeds its byte limit.");
        this.data = data;
    }
    internal BencodeNode Read()
    {
        BencodeNode root = ReadNode(0);
        if (position != data.Length) throw new FormatException("Trailing bencode data.");
        return root;
    }
    private BencodeNode ReadNode(int depth)
    {
        if (depth > MaximumDepth || ++tokens > MaximumTokens || position >= data.Length)
            throw new FormatException("Truncated or excessively complex bencode.");
        int start = position;
        byte marker = data[position];
        BencodeNode node;
        if (marker == 'i')
        {
            int digits = ++position;
            while (position < data.Length && data[position] != 'e') position++;
            if (position == data.Length) throw new FormatException("Unterminated integer.");
            ReadOnlySpan<byte> value = data.AsSpan(digits, position - digits);
            int sign = value.Length > 0 && value[0] == '-' ? 1 : 0;
            if (value.Length == sign || value.Length - sign > 1 && value[sign] == '0' ||
                sign == 1 && value.Length == 2 && value[1] == '0') throw new FormatException("Noncanonical bencode integer.");
            foreach (byte digit in value[sign..])
                if (digit < '0' || digit > '9') throw new FormatException("Invalid bencode integer.");
            if (!long.TryParse(Encoding.ASCII.GetString(value), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long number))
                throw new FormatException("Bencode integer overflows Int64.");
            position++;
            node = new() { Start = start, Integer = number };
        }
        else if (marker == 'd')
        {
            position++;
            var map = new Dictionary<string, BencodeNode>(StringComparer.Ordinal);
            ReadOnlyMemory<byte>? previous = null;
            while (position < data.Length && data[position] != 'e')
            {
                if (++tokens > MaximumTokens) throw new FormatException("Too many bencode tokens.");
                ReadOnlyMemory<byte> key = ReadBytes();
                if (previous.HasValue && previous.Value.Span.SequenceCompareTo(key.Span) >= 0)
                    throw new FormatException("Duplicate or unsorted bencode dictionary key.");
                previous = key;
                map.Add(Encoding.Latin1.GetString(key.Span), ReadNode(depth + 1));
            }
            EndContainer();
            node = new() { Start = start, Dictionary = map };
        }
        else if (marker == 'l')
        {
            position++;
            var list = new List<BencodeNode>();
            while (position < data.Length && data[position] != 'e') list.Add(ReadNode(depth + 1));
            EndContainer();
            node = new() { Start = start, List = list };
        }
        else node = new() { Start = start, Bytes = ReadBytes() };
        node.End = position;
        return node;
    }
    private ReadOnlyMemory<byte> ReadBytes()
    {
        int start = position;
        long length = 0;
        while (position < data.Length && data[position] != ':')
        {
            byte digit = data[position++];
            if (digit < '0' || digit > '9' || position - start > 8) throw new FormatException("Invalid bencode string length.");
            length = length * 10 + digit - '0';
        }
        if (position == data.Length || position == start || position - start > 1 && data[start] == '0')
            throw new FormatException("Truncated or noncanonical byte string.");
        position++;
        if (length > data.Length - position) throw new FormatException("Truncated bencode string.");
        var result = data.AsMemory(position, (int)length);
        position += (int)length;
        return result;
    }
    private void EndContainer()
    {
        if (position >= data.Length || data[position++] != 'e') throw new FormatException("Unterminated bencode container.");
    }
}
