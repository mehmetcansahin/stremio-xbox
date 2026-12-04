using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Stremio.State;

public enum PrototypePhase
{
    Idle,
    PlatformChecking,
    ResolvingMetadata,
    Buffering,
    Playing,
    Paused,
    RecoveringNetwork,
    Stopping,
    Faulted
}

public enum PrototypeErrorCode
{
    None,
    InvalidMagnet,
    NotXbox,
    MetadataTimeout,
    MetadataInvalid,
    NoPeers,
    NetworkUnavailable,
    UnsupportedMedia,
    InsufficientDisk,
    CacheExhausted,
    StorageFailure,
    TorrentEngineFailure,
    PlaybackFailure,
    AotIncompatible,
    PlaybackStartupTimeout
}

public sealed class PrototypeState : INotifyPropertyChanged
{
    private PrototypePhase phase = PrototypePhase.Idle;
    private string statusMessage = "Hazır.";
    private PrototypeErrorCode errorCode;

    public event PropertyChangedEventHandler? PropertyChanged;

    public PrototypePhase Phase
    {
        get => phase;
        private set => SetField(ref phase, value);
    }

    public string StatusMessage
    {
        get => statusMessage;
        private set => SetField(ref statusMessage, value);
    }

    public PrototypeErrorCode ErrorCode
    {
        get => errorCode;
        private set => SetField(ref errorCode, value);
    }

    public void TransitionTo(PrototypePhase nextPhase, string message)
    {
        ErrorCode = PrototypeErrorCode.None;
        Phase = nextPhase;
        StatusMessage = message;
    }

    public void SetError(PrototypeErrorCode code, string message)
    {
        ErrorCode = code;
        Phase = PrototypePhase.Faulted;
        StatusMessage = message;
    }

    public void SetRecoverableError(
        PrototypePhase recoveryPhase,
        PrototypeErrorCode code,
        string message)
    {
        ErrorCode = code;
        Phase = recoveryPhase;
        StatusMessage = message;
    }

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
