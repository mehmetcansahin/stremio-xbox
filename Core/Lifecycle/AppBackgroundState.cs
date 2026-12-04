namespace Stremio.Lifecycle;

/// <summary>
/// Foreground/background bookkeeping for releasing resources before a
/// suspend and restoring them only when the app is visible again. UI thread
/// only.
/// </summary>
/// <remarks>
/// On Xbox the guide's media panel resumes a suspended app without showing
/// it and suspends it again about 10 s later. Work done in that window (the
/// old resume path rebuilt the torrent engine) runs in the background, and a
/// restore that finishes after a new suspend began would undo that suspend's
/// release. So: a release bumps a
/// generation, a restore starts only in the foreground, and it completes
/// only if the app is still in the foreground and no newer release began.
/// </remarks>
internal sealed class AppBackgroundState
{
    private long releaseGeneration;

    public bool IsInBackground { get; private set; }

    /// <summary>True from a release until the restore that undoes it completes.</summary>
    public bool IsReleased { get; private set; }

    public void EnterBackground() => IsInBackground = true;

    public void LeaveBackground() => IsInBackground = false;

    /// <summary>Marks resources as released; a restore started earlier can no longer complete.</summary>
    public long BeginRelease()
    {
        IsReleased = true;
        return ++releaseGeneration;
    }

    /// <summary>
    /// Returns the release generation a restore would undo, or null when
    /// nothing was released or the app is still in the background.
    /// </summary>
    public long? BeginRestore() =>
        IsReleased && !IsInBackground ? releaseGeneration : null;

    /// <summary>
    /// Completes the restore of <paramref name="generation"/> when the app is
    /// still in the foreground and no newer release began since.
    /// </summary>
    public bool TryCompleteRestore(long generation)
    {
        if (!IsReleased || IsInBackground || generation != releaseGeneration)
            return false;

        IsReleased = false;
        return true;
    }
}
