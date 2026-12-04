using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Stremio.Torrents;

/// <summary>Validated magnet input, independent of the torrent engine.</summary>
public sealed class MagnetDescriptor
{
    public const int MaximumUriLength = 64 * 1024;
    public InfoHashes InfoHashes { get; }
    public string? Name { get; }
    public IReadOnlyList<string> AnnounceUrls { get; }
    public IReadOnlyList<string> Webseeds { get; }
    public IReadOnlyList<Uri> ExactSources { get; }
    /// <summary>
    /// The magnet's x.pe peer hints as host:port, IPv6 hosts in brackets, in
    /// the order given.
    /// </summary>
    public IReadOnlyList<string> PeerEndpoints { get; }
    public string OriginalUri { get; }
    public long? Size { get; }

    public MagnetDescriptor(InfoHashes hashes, string? name = null, IEnumerable<string>? announceUrls = null,
        IEnumerable<string>? webseeds = null, long? size = null, IEnumerable<string>? peerEndpoints = null)
    {
        ArgumentNullException.ThrowIfNull(hashes);
        if (size < 0) throw new ArgumentOutOfRangeException(nameof(size));
        InfoHashes = hashes;
        Name = name;
        AnnounceUrls = ValidateEndpoints(announceUrls, true);
        Webseeds = ValidateEndpoints(webseeds, false);
        ExactSources = Array.Empty<Uri>();
        string[] peers = (peerEndpoints ?? []).Take(257).Select(ValidatePeerEndpoint).ToArray();
        if (peers.Length > 256) throw new FormatException("Too many endpoints.");
        PeerEndpoints = Array.AsReadOnly(peers);
        Size = size;
        var uri = new StringBuilder("magnet:?");
        if (hashes.V1 is not null) uri.Append("xt=urn:btih:").Append(hashes.V1.ToHex());
        if (hashes.V2 is not null)
        {
            if (hashes.V1 is not null) uri.Append('&');
            uri.Append("xt=urn:btmh:1220").Append(hashes.V2.ToHex());
        }
        if (name is not null) uri.Append("&dn=").Append(Uri.EscapeDataString(name));
        foreach (string tracker in AnnounceUrls) uri.Append("&tr=").Append(Uri.EscapeDataString(tracker));
        foreach (string seed in Webseeds) uri.Append("&ws=").Append(Uri.EscapeDataString(seed));
        if (size.HasValue) uri.Append("&xl=").Append(size.Value.ToString(CultureInfo.InvariantCulture));
        // Unescaped: libtorrent's parse_magnet_uri does not unescape x.pe.
        foreach (string peer in PeerEndpoints) uri.Append("&x.pe=").Append(peer);
        OriginalUri = uri.ToString();
        if (OriginalUri.Length > MaximumUriLength) throw new FormatException("Magnet exceeds the input limit.");
    }

    private MagnetDescriptor(InfoHashes hashes, string? name, List<string> trackers, List<string> webseeds,
        List<Uri> exactSources, List<string> peerEndpoints, string original, long? size)
    {
        InfoHashes = hashes; Name = name; AnnounceUrls = trackers.AsReadOnly(); Webseeds = webseeds.AsReadOnly();
        ExactSources = exactSources.AsReadOnly(); PeerEndpoints = peerEndpoints.AsReadOnly();
        OriginalUri = original; Size = size;
    }

    public static MagnetDescriptor Parse(string input)
    {
        if (string.IsNullOrWhiteSpace(input) || input.Length > MaximumUriLength ||
            !input.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase) || input.Any(char.IsControl))
            throw new FormatException("Invalid magnet URI.");
        int fragment = input.IndexOf('#');
        string query = input[8..(fragment < 0 ? input.Length : fragment)];
        string[] parameters = query.Split('&', StringSplitOptions.RemoveEmptyEntries);
        if (parameters.Length > 256) throw new FormatException("Too many magnet parameters.");
        InfoHash? v1 = null, v2 = null;
        string? name = null;
        long? size = null;
        var trackers = new List<string>();
        var seeds = new List<string>();
        var sources = new List<Uri>();
        var peers = new List<string>();
        foreach (string parameter in parameters)
        {
            int split = parameter.IndexOf('=');
            if (split <= 0) throw new FormatException("Malformed magnet parameter.");
            string key = Decode(parameter[..split]).ToLowerInvariant();
            string value = Decode(parameter[(split + 1)..]);
            switch (key)
            {
                case "xt":
                    if (value.StartsWith("urn:btih:", StringComparison.OrdinalIgnoreCase))
                    {
                        if (v1 is not null) throw new FormatException("Duplicate v1 exact topic.");
                        string hash = value[9..];
                        v1 = hash.Length == 32 ? DecodeBase32(hash) : InfoHash.FromHex(hash);
                        if (v1.Length != 20) throw new FormatException("Invalid v1 exact topic.");
                    }
                    else if (value.StartsWith("urn:btmh:", StringComparison.OrdinalIgnoreCase))
                    {
                        if (v2 is not null || value.Length != 77 || !value.AsSpan(9, 4).Equals("1220", StringComparison.OrdinalIgnoreCase))
                            throw new FormatException("Invalid or duplicate SHA-256 multihash exact topic.");
                        v2 = InfoHash.FromHex(value[13..]);
                    }
                    break;
                case "dn":
                    if (name is not null) throw new FormatException("Duplicate display name.");
                    name = value;
                    break;
                case "xl":
                    if (size.HasValue || !long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long length))
                        throw new FormatException("Invalid or duplicate size.");
                    size = length;
                    break;
                case "tr": ValidateEndpoint(value, true); trackers.Add(value); break;
                case "ws": ValidateEndpoint(value, false); seeds.Add(value); break;
                case "xs": case "as": sources.Add(ValidateEndpoint(value, false)); break;
                case "x.pe": peers.Add(ValidatePeerEndpoint(value)); break;
            }
        }
        if (v1 is null && v2 is null) throw new FormatException("A supported exact topic is required.");
        return new(new InfoHashes(v1, v2), name, trackers, seeds, sources, peers, input, size);
    }

    public override string ToString() => OriginalUri;

    private static IReadOnlyList<string> ValidateEndpoints(IEnumerable<string>? endpoints, bool tracker)
    {
        string[] values = (endpoints ?? []).Take(257).Select(value => { ValidateEndpoint(value, tracker); return value; }).ToArray();
        if (values.Length > 256) throw new FormatException("Too many endpoints.");
        return Array.AsReadOnly(values);
    }

    private static Uri ValidateEndpoint(string value, bool tracker)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl) ||
            !Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) || string.IsNullOrEmpty(uri.Host) ||
            uri.Scheme == "udp" && (uri.UserInfo.Length != 0 || uri.Port <= 0) || uri.Fragment.Length != 0 ||
            !(uri.Scheme is "https" or "http" || tracker && uri.Scheme == "udp"))
            throw new FormatException("Invalid tracker or source URL.");
        return uri;
    }

    // A peer hint is host:port; the result keeps IPv6 hosts in brackets.
    private static string ValidatePeerEndpoint(string value)
    {
        if (!Uri.TryCreate("tcp://" + value, UriKind.Absolute, out Uri? peer) || peer.Port is <= 0 or > 65535 ||
            peer.UserInfo.Length != 0 || peer.AbsolutePath != "/" || peer.Query.Length != 0 || peer.Fragment.Length != 0)
            throw new FormatException("Invalid peer endpoint.");
        return $"{peer.Host}:{peer.Port.ToString(CultureInfo.InvariantCulture)}";
    }

    private static string Decode(string value)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(value.Replace('+', ' '));
        var bytes = new List<byte>(utf8.Length);
        for (int i = 0; i < utf8.Length; i++)
        {
            if (utf8[i] != '%') { bytes.Add(utf8[i]); continue; }
            if (i + 2 >= utf8.Length || !IsHex(utf8[i + 1]) || !IsHex(utf8[i + 2]) || !byte.TryParse(Encoding.ASCII.GetString(utf8, i + 1, 2), NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture, out byte decoded)) throw new FormatException("Invalid percent escape.");
            bytes.Add(decoded); i += 2;
        }
        try
        {
            string result = new UTF8Encoding(false, true).GetString(bytes.ToArray());
            if (result.Any(char.IsControl)) throw new FormatException("Control character in magnet input.");
            return result;
        }
        catch (DecoderFallbackException error) { throw new FormatException("Invalid UTF-8 magnet input.", error); }
    }

    private static bool IsHex(byte value) => value is >= (byte)'0' and <= (byte)'9' or >= (byte)'A' and <= (byte)'F' or >= (byte)'a' and <= (byte)'f';

    private static InfoHash DecodeBase32(string value)
    {
        Span<byte> result = stackalloc byte[20];
        int bits = 0, accumulator = 0, index = 0;
        foreach (char character in value.ToUpperInvariant())
        {
            int digit = character is >= 'A' and <= 'Z' ? character - 'A' : character is >= '2' and <= '7' ? character - '2' + 26 : -1;
            if (digit < 0) throw new FormatException("Invalid base32 infohash.");
            accumulator = (accumulator << 5) | digit; bits += 5;
            if (bits >= 8) { bits -= 8; result[index++] = (byte)(accumulator >> bits); }
        }
        return new(result);
    }
}
