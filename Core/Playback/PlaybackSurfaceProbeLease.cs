using System;

namespace Stremio.Playback;

// Testable ownership for the explicit QA probe. Application callers are compiled
// only under STREMIO_QA_CHANNEL; this does not select ordinary playback behavior.
public enum PlaybackSurfaceProbeMode
{
    Ordinary,
    SourceFirstAttached,
    SourceFirstHeadless,
    AttachFirstDirect,
    SourceFirstLateAttach,
    SourceFirstLateAttachObserveSource,
    SourceFirstLateAttachRestoreSource,
    SourceFirstLateAttachRestoreSourceRequestedPlay,
    SourceFirstLateAttachRestoreSourceOwnedSmtc,
}

internal static class PlaybackSurfaceProbeModeParser
{
    public static PlaybackSurfaceProbeMode Parse(string? text) => text?.Trim() switch
    {
        "source-first-attached" => PlaybackSurfaceProbeMode.SourceFirstAttached,
        "source-first-headless" => PlaybackSurfaceProbeMode.SourceFirstHeadless,
        "attach-first-direct" => PlaybackSurfaceProbeMode.AttachFirstDirect,
        "source-first-late-attach" => PlaybackSurfaceProbeMode.SourceFirstLateAttach,
        "source-first-late-attach-observe-source" => PlaybackSurfaceProbeMode.SourceFirstLateAttachObserveSource,
        "source-first-late-attach-restore-source" => PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSource,
        "source-first-late-attach-restore-source-requested-play" => PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceRequestedPlay,
        "source-first-late-attach-restore-source-owned-smtc" => PlaybackSurfaceProbeMode.SourceFirstLateAttachRestoreSourceOwnedSmtc,
        _ => PlaybackSurfaceProbeMode.Ordinary,
    };
}

internal enum PlaybackSurfaceProbeOrder
{
    SourceFirst,
    AttachFirst,
}

internal sealed class PlaybackSurfaceProbeLease<TPlayer> where TPlayer : class
{
    private TPlayer? player;
    private bool attachmentAttempted;

    public bool IsOwner(TPlayer owner) => ReferenceEquals(player, owner);

    public bool TryAttachRetained(TPlayer owner, Action<TPlayer> attachSurface)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(attachSurface);
        if (!IsOwner(owner) || attachmentAttempted) return false;
        attachmentAttempted = true;
        attachSurface(owner);
        // Never restore ownership/flags after an external callback retires it.
        return true;
    }

    public void Prepare(TPlayer owner, bool attach, Action<TPlayer> assignSource,
        Action<TPlayer> attachSurface,
        PlaybackSurfaceProbeOrder order = PlaybackSurfaceProbeOrder.SourceFirst)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(assignSource);
        ArgumentNullException.ThrowIfNull(attachSurface);
        if (order is not PlaybackSurfaceProbeOrder.SourceFirst and not PlaybackSurfaceProbeOrder.AttachFirst ||
            order == PlaybackSurfaceProbeOrder.AttachFirst && !attach)
            throw new ArgumentOutOfRangeException(nameof(order));
        if (player is not null) throw new InvalidOperationException("A source probe is already active.");
        // A COM setter can change state before throwing; retain its owner first.
        player = owner;
        if (attach && order == PlaybackSurfaceProbeOrder.AttachFirst)
        {
            attachmentAttempted = true;
            attachSurface(owner);
        }
        assignSource(owner);
        if (attach && order == PlaybackSurfaceProbeOrder.SourceFirst)
        {
            attachmentAttempted = true;
            attachSurface(owner);
        }
    }

    public bool Release(Action<TPlayer> clearSource, Action detachSurface)
    {
        ArgumentNullException.ThrowIfNull(clearSource);
        ArgumentNullException.ThrowIfNull(detachSurface);
        TPlayer? retired = player;
        bool detach = attachmentAttempted;
        player = null;
        attachmentAttempted = false;
        if (retired is null) return false;
        // Retire before external calls; repeated/reentrant cleanup is a no-op.
        PlaybackCleanupCoordinator.ThrowIfFailed(PlaybackCleanupCoordinator.Cleanup(
            () => clearSource(retired), detach ? detachSurface : null));
        return true;
    }
}
