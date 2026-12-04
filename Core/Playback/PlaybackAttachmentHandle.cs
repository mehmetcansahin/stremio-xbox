namespace Stremio.Playback;

public readonly record struct PlaybackAttachmentHandle(long Generation)
{
    public bool IsValid => Generation > 0;
}
