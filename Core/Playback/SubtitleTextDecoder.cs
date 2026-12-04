using System;
using System.Text;
using System.Text.Unicode;

namespace Stremio.Playback;

/// <summary>
/// How <see cref="SubtitleTextDecoder"/> read a subtitle file.
/// </summary>
public enum SubtitleTextSourceEncoding
{
    Empty,
    Utf8Bom,
    Utf16LittleEndianBom,
    Utf16BigEndianBom,
    Utf32LittleEndianBom,
    Utf32BigEndianBom,
    Utf8,
    Legacy,
}

/// <summary>
/// The bytes to hand to TimedTextSource and how the source file was read.
/// </summary>
public readonly record struct SubtitleTextDecodeResult(
    byte[] Data,
    SubtitleTextSourceEncoding SourceEncoding)
{
    /// <summary>
    /// True when <see cref="Data"/> is UTF-8 that starts with a BOM.
    /// </summary>
    public bool IsUtf8WithBom => SourceEncoding is not
        (SubtitleTextSourceEncoding.Empty or SubtitleTextSourceEncoding.Legacy);
}

/// <summary>
/// Picks the text encoding of a subtitle file before Windows sees it.
/// TimedTextSource guesses the encoding of a file without a BOM per file:
/// on Xbox it read the UTF-8 Sintel.ru.srt as cp1252 ("Ñ‡Ñ‚Ð¾") while the
/// UTF-8 Polish and Spanish files came out right. The rule:
/// 1. A BOM (UTF-8, UTF-16 LE/BE, UTF-32 LE/BE) decides.
/// 2. Valid UTF-8 without NUL bytes is UTF-8. An incomplete sequence in the
///    last bytes (a cut-off file) becomes U+FFFD instead of disqualifying
///    the whole file.
/// 3. Anything else is a legacy code page file (Latin-1 Sintel.it/pt.srt).
///    Its bytes go through unchanged, so Windows keeps guessing for it as
///    before.
/// Rules 1 and 2 hand Windows UTF-8 with a BOM, which it does not guess.
/// </summary>
public static class SubtitleTextDecoder
{
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];
    private static readonly byte[] Utf16LittleEndianBom = [0xFF, 0xFE];
    private static readonly byte[] Utf16BigEndianBom = [0xFE, 0xFF];
    private static readonly byte[] Utf32LittleEndianBom = [0xFF, 0xFE, 0x00, 0x00];
    private static readonly byte[] Utf32BigEndianBom = [0x00, 0x00, 0xFE, 0xFF];
    private static readonly byte[] ReplacementCharacter = [0xEF, 0xBF, 0xBD];

    // Plain-text formats whose encoding TimedTextSource has to guess.
    // TTML/DFXP declare their encoding in the XML prolog, and SUB/IDX/SUP
    // are binary bitmap formats, so those stay untouched.
    private static readonly string[] TextExtensions = [".srt", ".ssa", ".ass", ".vtt"];

    // A remote URL that names one of these is left to Windows whatever the
    // server's Content-Type says.
    private static readonly string[] OtherSubtitleExtensions =
        [".ttml", ".dfxp", ".xml", ".sub", ".idx", ".sup"];

    // Media types of the plain-text formats. OpenSubtitles v3 download URLs
    // have no extension and come as "application/x-subrip; charset=utf-8".
    // text/plain is not here: it says nothing about the format.
    private static readonly string[] TextMediaTypes =
    [
        "application/x-subrip",
        "application/srt",
        "text/srt",
        "text/vtt",
        "text/x-ssa",
        "text/x-ass",
        "application/x-ssa",
        "application/x-ass",
    ];

    public static bool AppliesTo(string path) =>
        IsOneOf(System.IO.Path.GetExtension(path), TextExtensions);

    /// <summary>
    /// For an addon or sidecar subtitle: the URL path decides when it names
    /// a subtitle format, otherwise the server's Content-Type does.
    /// </summary>
    public static bool AppliesTo(Uri url, string? contentType)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!url.IsAbsoluteUri)
            return false;

        string extension = System.IO.Path.GetExtension(url.AbsolutePath);
        if (IsOneOf(extension, TextExtensions))
            return true;
        if (IsOneOf(extension, OtherSubtitleExtensions))
            return false;

        int parameters = contentType?.IndexOf(';') ?? -1;
        string mediaType = (parameters < 0 ? contentType : contentType![..parameters])
            ?.Trim() ?? string.Empty;
        return IsOneOf(mediaType, TextMediaTypes);
    }

    private static bool IsOneOf(string value, string[] candidates) =>
        Array.Exists(
            candidates,
            candidate => string.Equals(
                candidate,
                value,
                StringComparison.OrdinalIgnoreCase));

    public static SubtitleTextDecodeResult NormalizeToUtf8WithBom(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        ReadOnlySpan<byte> bytes = data;
        if (bytes.IsEmpty)
            return new(data, SubtitleTextSourceEncoding.Empty);

        // UTF-32 LE starts with the UTF-16 LE BOM, so it is checked first.
        if (bytes.StartsWith(Utf8Bom))
            return new(data, SubtitleTextSourceEncoding.Utf8Bom);
        if (bytes.StartsWith(Utf32LittleEndianBom))
        {
            return Reencode(
                bytes[Utf32LittleEndianBom.Length..],
                new UTF32Encoding(bigEndian: false, byteOrderMark: false),
                SubtitleTextSourceEncoding.Utf32LittleEndianBom);
        }
        if (bytes.StartsWith(Utf32BigEndianBom))
        {
            return Reencode(
                bytes[Utf32BigEndianBom.Length..],
                new UTF32Encoding(bigEndian: true, byteOrderMark: false),
                SubtitleTextSourceEncoding.Utf32BigEndianBom);
        }
        if (bytes.StartsWith(Utf16LittleEndianBom))
        {
            return Reencode(
                bytes[Utf16LittleEndianBom.Length..],
                Encoding.Unicode,
                SubtitleTextSourceEncoding.Utf16LittleEndianBom);
        }
        if (bytes.StartsWith(Utf16BigEndianBom))
        {
            return Reencode(
                bytes[Utf16BigEndianBom.Length..],
                Encoding.BigEndianUnicode,
                SubtitleTextSourceEncoding.Utf16BigEndianBom);
        }

        // NUL never appears in a text subtitle, but every ASCII character of
        // UTF-16 without a BOM carries one, and that is still valid UTF-8.
        if (bytes.Contains((byte)0))
            return new(data, SubtitleTextSourceEncoding.Legacy);

        int validLength = GetUtf8ValidLength(bytes);
        if (validLength < 0)
            return new(data, SubtitleTextSourceEncoding.Legacy);

        bool truncated = validLength < bytes.Length;
        byte[] normalized = new byte[
            Utf8Bom.Length + validLength + (truncated ? ReplacementCharacter.Length : 0)];
        Utf8Bom.CopyTo(normalized, 0);
        bytes[..validLength].CopyTo(normalized.AsSpan(Utf8Bom.Length));
        if (truncated)
            ReplacementCharacter.CopyTo(normalized, Utf8Bom.Length + validLength);
        return new(normalized, SubtitleTextSourceEncoding.Utf8);
    }

    // Returns the length of the UTF-8 text before an incomplete final
    // sequence, or -1 when the bytes are not UTF-8.
    private static int GetUtf8ValidLength(ReadOnlySpan<byte> bytes)
    {
        if (Utf8.IsValid(bytes))
            return bytes.Length;

        // An incomplete sequence is at most three bytes: a lead byte and up
        // to two continuation bytes.
        int tailStart = bytes.Length - 1;
        while (tailStart > bytes.Length - 3 &&
               tailStart > 0 &&
               (bytes[tailStart] & 0xC0) == 0x80)
        {
            tailStart--;
        }

        ReadOnlySpan<byte> tail = bytes[tailStart..];
        return Rune.DecodeFromUtf8(tail, out _, out _) ==
               System.Buffers.OperationStatus.NeedMoreData &&
               Utf8.IsValid(bytes[..tailStart])
            ? tailStart
            : -1;
    }

    private static SubtitleTextDecodeResult Reencode(
        ReadOnlySpan<byte> body,
        Encoding encoding,
        SubtitleTextSourceEncoding sourceEncoding)
    {
        string text = encoding.GetString(body);
        byte[] normalized = new byte[Utf8Bom.Length + Encoding.UTF8.GetByteCount(text)];
        Utf8Bom.CopyTo(normalized, 0);
        Encoding.UTF8.GetBytes(text, normalized.AsSpan(Utf8Bom.Length));
        return new(normalized, sourceEncoding);
    }
}
