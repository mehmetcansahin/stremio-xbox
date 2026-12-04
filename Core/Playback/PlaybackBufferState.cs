namespace Stremio.Playback;

public sealed class PlaybackBufferState
{
    public double ProgressPercent { get; private set; }

    public void MarkBufferingStarted()
    {
        ProgressPercent = 0;
    }

    public void MarkBufferingEnded()
    {
        ProgressPercent = 100;
    }
}
