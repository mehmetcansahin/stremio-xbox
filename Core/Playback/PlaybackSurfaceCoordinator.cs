using System;

namespace Stremio.Playback;

public interface IPlaybackSurface<TPlayer, TSource>
    where TPlayer : class
    where TSource : class
{
    TPlayer? Player { get; }

    TSource? Source { get; set; }

    bool IsFullWindow { get; set; }

    void SetPlayer(TPlayer? player);
}

public sealed class PlaybackSurfaceCoordinator<TPlayer, TSource>
    where TPlayer : class
    where TSource : class
{
    private readonly IPlaybackSurface<TPlayer, TSource> surface;

    public PlaybackSurfaceCoordinator(IPlaybackSurface<TPlayer, TSource> surface)
    {
        this.surface = surface;
    }

    public void AttachAndPlay(
        TPlayer player,
        TSource source,
        Action<TPlayer> play)
    {
        ArgumentNullException.ThrowIfNull(player);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(play);

        Attach(player, source);
        play(player);
    }

    public void Attach(TPlayer player, TSource source)
    {
        ArgumentNullException.ThrowIfNull(player);
        ArgumentNullException.ThrowIfNull(source);

        surface.SetPlayer(player);
        surface.Source = source;
    }

    public void Detach()
    {
        Exception? error = PlaybackCleanupCoordinator.Cleanup(
            () => surface.Source = null,
            () => surface.SetPlayer(null),
            () => surface.IsFullWindow = false);
        PlaybackCleanupCoordinator.ThrowIfFailed(error);
    }
}
