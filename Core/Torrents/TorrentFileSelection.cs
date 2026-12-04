namespace Stremio.Torrents;

public sealed record TorrentFileSelectionHint(
    int? FileIndex,
    string? FileName,
    long? VideoSize);

public enum TorrentFileSelectionSource
{
    None,
    FileIndex,
    FileName,
    VideoSize,
    Automatic,
}

public enum TorrentFileSelectionError
{
    None,
    FileIndexOutOfRange,
    UnsupportedMedia,
    NoPlayableFile,
}

public sealed record TorrentFileSelectionResult(
    TorrentFileItem? File,
    TorrentFileSelectionSource Source,
    TorrentFileSelectionError Error)
{
    public bool IsSuccess => File is not null && Error == TorrentFileSelectionError.None;
}
