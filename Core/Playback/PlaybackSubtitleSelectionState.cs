namespace Stremio.Playback;

/// <summary>
/// Keeps an asynchronously resolving subtitle source from overriding an explicit
/// track selection (including Off) made by the user during the current playback.
/// </summary>
public sealed class PlaybackSubtitleSelectionState
{
    public bool IsUserSelectionLocked { get; private set; }

    public bool ShouldApplyDefault => !IsUserSelectionLocked;

    public void LockUserSelection()
    {
        IsUserSelectionLocked = true;
    }

    public void Reset()
    {
        IsUserSelectionLocked = false;
    }
}
