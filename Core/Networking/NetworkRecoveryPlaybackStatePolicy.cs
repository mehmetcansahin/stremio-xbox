using Stremio.State;

namespace Stremio.Networking;

public static class NetworkRecoveryPlaybackStatePolicy
{
    public static bool ShouldPreserveWarning(
        PrototypePhase phase,
        PrototypeErrorCode errorCode)
    {
        return phase == PrototypePhase.RecoveringNetwork &&
               (errorCode == PrototypeErrorCode.NetworkUnavailable ||
                errorCode == PrototypeErrorCode.NoPeers);
    }

    public static bool IsPlaybackPhase(PrototypePhase phase)
    {
        return phase == PrototypePhase.Playing ||
               phase == PrototypePhase.Paused ||
               phase == PrototypePhase.Buffering;
    }
}

public sealed record NetworkRecoveryPlaybackTransition(
    PrototypePhase Phase,
    string Message);

public sealed class NetworkRecoveryPlaybackStateTracker
{
    private bool _recoveryActive;
    private NetworkRecoveryPlaybackTransition? _playbackState;

    public void BeginRecovery(PrototypePhase phase, string message)
    {
        if (_recoveryActive)
            return;

        _recoveryActive = true;
        if (NetworkRecoveryPlaybackStatePolicy.IsPlaybackPhase(phase))
            _playbackState = new NetworkRecoveryPlaybackTransition(phase, message);
    }

    private void DeferPlaybackTransition(PrototypePhase phase, string message)
    {
        if (!NetworkRecoveryPlaybackStatePolicy.IsPlaybackPhase(phase))
            return;

        _recoveryActive = true;
        _playbackState = new NetworkRecoveryPlaybackTransition(phase, message);
    }

    public NetworkRecoveryPlaybackTransition? HandlePlaybackTransition(
        PrototypePhase currentPhase,
        PrototypeErrorCode currentErrorCode,
        PrototypePhase nextPhase,
        string message)
    {
        if (NetworkRecoveryPlaybackStatePolicy.ShouldPreserveWarning(
                currentPhase,
                currentErrorCode))
        {
            DeferPlaybackTransition(nextPhase, message);
            return null;
        }

        return new NetworkRecoveryPlaybackTransition(nextPhase, message);
    }

    public NetworkRecoveryPlaybackTransition CompleteRecovery(string fallbackMessage)
    {
        NetworkRecoveryPlaybackTransition transition = _playbackState ??
            new NetworkRecoveryPlaybackTransition(
                PrototypePhase.Buffering,
                fallbackMessage);
        Reset();
        return transition;
    }

    public void Reset()
    {
        _recoveryActive = false;
        _playbackState = null;
    }
}
