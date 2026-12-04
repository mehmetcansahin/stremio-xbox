namespace Stremio.Playback;

public static class PlaybackFailureMessagePolicy
{
    public const string DefaultMessage =
        "Playback error, please try again.";

    public static string Normalize(string? message)
    {
        // Native player, HTTP and codec failures can contain implementation
        // details, URLs or device-specific text. Keep those details in the
        // diagnostic log and expose only the stable public copy to the UI.
        _ = message;
        return DefaultMessage;
    }

    public static string PreferPublicStatus(
        string? publicStatus,
        string fallback)
    {
        return string.IsNullOrWhiteSpace(publicStatus)
            ? fallback
            : publicStatus;
    }
}
