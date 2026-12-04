using System;

namespace Stremio.Torrents;

public sealed record TorrentFileItem(string Path, long Length, int Index = -1)
{
    public const string Mp4ContentType = "video/mp4";
    public const string MatroskaContentType = "video/x-matroska";

    private static readonly string[] SubtitleExtensions =
    [
        ".srt",
        ".vtt",
        ".ttml",
        ".dfxp",
        ".ssa",
        ".ass",
        ".sub",
        ".idx",
        ".sup",
    ];

    public string DisplayName => System.IO.Path.GetFileName(Path);

    public string? MediaContentType
    {
        get
        {
            string extension = System.IO.Path.GetExtension(Path);
            if (string.Equals(extension, ".mp4", StringComparison.OrdinalIgnoreCase))
                return Mp4ContentType;
            if (string.Equals(extension, ".mkv", StringComparison.OrdinalIgnoreCase))
                return MatroskaContentType;
            return null;
        }
    }

    public bool IsSelectable => MediaContentType is not null;

    public bool IsSubtitle => Array.Exists(
        SubtitleExtensions,
        extension => string.Equals(
            System.IO.Path.GetExtension(Path),
            extension,
            StringComparison.OrdinalIgnoreCase));
}
