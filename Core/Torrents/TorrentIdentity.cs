using System;

namespace Stremio.Torrents;

/// <summary>An application-owned full v1 SHA-1 or v2 SHA-256 torrent identity.</summary>
public sealed class InfoHash : IEquatable<InfoHash>
{
    private readonly byte[] bytes;
    public int Length => bytes.Length;
    public InfoHash(ReadOnlySpan<byte> value)
    {
        if (value.Length is not (20 or 32))
            throw new ArgumentException("A torrent hash must contain 20 or 32 bytes.", nameof(value));
        bytes = value.ToArray();
    }
    public static InfoHash FromHex(string value)
    {
        if (value is null || value.Length is not (40 or 64))
            throw new FormatException("Invalid torrent hash length.");
        try { return new(Convert.FromHexString(value)); }
        catch (ArgumentException error) { throw new FormatException("Invalid hexadecimal torrent hash.", error); }
    }
    public string ToHex() => Convert.ToHexString(bytes);
    public bool Equals(InfoHash? other) => other is not null && bytes.AsSpan().SequenceEqual(other.bytes);
    public override bool Equals(object? obj) => obj is InfoHash other && Equals(other);
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (byte value in bytes) hash.Add(value);
        return hash.ToHashCode();
    }
    public static bool operator ==(InfoHash? left, InfoHash? right) => Equals(left, right);
    public static bool operator !=(InfoHash? left, InfoHash? right) => !Equals(left, right);
    public override string ToString() => ToHex();
}

public sealed record InfoHashes
{
    public InfoHash? V1 { get; }
    public InfoHash? V2 { get; }
    public InfoHashes(InfoHash? v1, InfoHash? v2)
    {
        if (v1 is null && v2 is null || v1 is not null && v1.Length != 20 || v2 is not null && v2.Length != 32)
            throw new ArgumentException("At least one correctly sized torrent hash is required.");
        V1 = v1;
        V2 = v2;
    }
    /// <summary>Every requested identity must match; hybrid requests require both.</summary>
    public bool Matches(InfoHashes requested)
    {
        ArgumentNullException.ThrowIfNull(requested);
        return (requested.V1 is null || requested.V1 == V1) && (requested.V2 is null || requested.V2 == V2);
    }
}
