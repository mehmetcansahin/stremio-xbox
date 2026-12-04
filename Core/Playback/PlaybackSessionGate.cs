using System;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Playback;

public sealed class PlaybackSessionContext<TPlayer>
    where TPlayer : class
{
    private readonly PlaybackStartSignal startSignal = new();

    internal PlaybackSessionContext(TPlayer player, long generation)
    {
        Player = player;
        Generation = generation;
    }

    public long Generation { get; }

    internal TPlayer Player { get; }

    public Task WaitForStartAsync(CancellationToken cancellationToken)
    {
        return startSignal.WaitAsync(cancellationToken);
    }

    // A media failure dispatches cleanup that cancels this startup. Report the
    // failure, not the cancellation it caused; a cancellation with no recorded
    // failure (e.g. the user replaced the request) stays a cancellation.
    public Exception PreferStartFailure(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return error is OperationCanceledException && startSignal.Failure is { } failure
            ? failure
            : error;
    }

    internal void MarkMediaOpened()
    {
        startSignal.MarkMediaOpened();
    }

    internal void MarkPlaying()
    {
        startSignal.MarkPlaying();
    }

    internal void MarkPausedByUser()
    {
        startSignal.MarkPausedByUser();
    }

    internal void MarkBufferingManaged()
    {
        startSignal.MarkBufferingManaged();
    }

    internal void MarkFailed(Exception exception)
    {
        startSignal.MarkFailed(exception);
    }
}

public sealed class PlaybackSessionGate<TPlayer>
    where TPlayer : class
{
    private readonly object gate = new();
    private long generation;
    private PlaybackSessionContext<TPlayer>? current;
    private PlaybackTimelineSnapshot playbackTimeline = PlaybackTimelineSnapshot.Empty;
    private PlaybackVideoDimensions videoDimensions = PlaybackVideoDimensions.Waiting;

    public PlaybackTimelineSnapshot PlaybackTimeline
    {
        get
        {
            lock (gate)
            {
                return playbackTimeline;
            }
        }
    }

    public PlaybackVideoDimensions VideoDimensions
    {
        get
        {
            lock (gate)
            {
                return videoDimensions;
            }
        }
    }

    public PlaybackSessionContext<TPlayer> Begin(TPlayer player)
    {
        ArgumentNullException.ThrowIfNull(player);

        lock (gate)
        {
            var context = new PlaybackSessionContext<TPlayer>(
                player,
                checked(++generation));
            current = context;
            playbackTimeline = PlaybackTimelineSnapshot.Empty;
            videoDimensions = PlaybackVideoDimensions.Waiting;
            return context;
        }
    }

    public void Invalidate()
    {
        lock (gate)
        {
            checked
            {
                generation++;
            }

            current = null;
            playbackTimeline = PlaybackTimelineSnapshot.Empty;
            videoDimensions = PlaybackVideoDimensions.Waiting;
        }
    }

    public bool IsCurrent(
        PlaybackSessionContext<TPlayer> context,
        TPlayer player)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(player);

        lock (gate)
        {
            return ReferenceEquals(current, context) &&
                context.Generation == generation &&
                ReferenceEquals(context.Player, player);
        }
    }

    public bool TryMarkMediaOpened(
        PlaybackSessionContext<TPlayer> context,
        TPlayer player)
    {
        if (!IsCurrent(context, player))
            return false;

        context.MarkMediaOpened();
        return true;
    }

    public bool TryMarkPlaying(
        PlaybackSessionContext<TPlayer> context,
        TPlayer player)
    {
        if (!IsCurrent(context, player))
            return false;

        context.MarkPlaying();
        return true;
    }

    public bool TryMarkPausedByUser(
        PlaybackSessionContext<TPlayer> context,
        TPlayer player)
    {
        if (!IsCurrent(context, player))
            return false;

        context.MarkPausedByUser();
        return true;
    }

    public bool TryMarkFailed(
        PlaybackSessionContext<TPlayer> context,
        TPlayer player,
        Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (!IsCurrent(context, player))
            return false;

        context.MarkFailed(exception);
        return true;
    }

    public bool TryUpdateVideoDimensions(
        PlaybackSessionContext<TPlayer> context,
        TPlayer player,
        uint width,
        uint height)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(player);
        if (width == 0 || height == 0)
            return false;

        lock (gate)
        {
            if (!ReferenceEquals(current, context) ||
                context.Generation != generation ||
                !ReferenceEquals(context.Player, player))
            {
                return false;
            }

            videoDimensions = new PlaybackVideoDimensions(
                width,
                height,
                PlaybackVideoDimensionsStatus.Available);
            return true;
        }
    }

    public bool TryUpdatePlaybackTimeline(
        PlaybackSessionContext<TPlayer> context,
        TPlayer player,
        TimeSpan position,
        TimeSpan? duration)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(player);

        lock (gate)
        {
            if (!ReferenceEquals(current, context) ||
                context.Generation != generation ||
                !ReferenceEquals(context.Player, player))
            {
                return false;
            }

            playbackTimeline = new PlaybackTimelineSnapshot(position, duration);
            return true;
        }
    }

    public bool TryMarkVideoDimensionsUnavailable(
        PlaybackSessionContext<TPlayer> context,
        TPlayer player)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(player);

        lock (gate)
        {
            if (!ReferenceEquals(current, context) ||
                context.Generation != generation ||
                !ReferenceEquals(context.Player, player))
            {
                return false;
            }

            videoDimensions = PlaybackVideoDimensions.Unavailable;
            return true;
        }
    }

    public bool TryDispatchCurrent(
        PlaybackSessionContext<TPlayer> context,
        TPlayer player,
        Action<Action> dispatch,
        Action callback)
    {
        ArgumentNullException.ThrowIfNull(dispatch);
        ArgumentNullException.ThrowIfNull(callback);
        if (!IsCurrent(context, player))
            return false;

        dispatch(() =>
        {
            if (IsCurrent(context, player))
                callback();
        });
        return true;
    }
}
