namespace Stremio.Playback;

public enum PlaybackVideoDimensionsStatus
{
    Waiting,
    Available,
    Unavailable,
}

public readonly record struct PlaybackVideoDimensions(
    uint Width,
    uint Height,
    PlaybackVideoDimensionsStatus Status)
{
    public static PlaybackVideoDimensions Waiting { get; } =
        new(0, 0, PlaybackVideoDimensionsStatus.Waiting);

    public static PlaybackVideoDimensions Unavailable { get; } =
        new(0, 0, PlaybackVideoDimensionsStatus.Unavailable);

    public bool IsAvailable =>
        Status == PlaybackVideoDimensionsStatus.Available &&
        Width > 0 &&
        Height > 0;

    public bool IsAtLeastUhd4K =>
        IsAvailable && Width >= 3840 && Height >= 2160;
}

public static class PlaybackVideoDimensionsFormatter
{
    public static string Format(PlaybackVideoDimensions dimensions)
    {
        return dimensions.Status switch
        {
            PlaybackVideoDimensionsStatus.Waiting => "Çözünürlük bekleniyor",
            PlaybackVideoDimensionsStatus.Unavailable => "Çözünürlük okunamadı",
            PlaybackVideoDimensionsStatus.Available when dimensions.IsAtLeastUhd4K =>
                dimensions.Width + "×" + dimensions.Height + " • 4K doğrulandı",
            PlaybackVideoDimensionsStatus.Available =>
                dimensions.Width + "×" + dimensions.Height,
            _ => "Çözünürlük okunamadı",
        };
    }
}
