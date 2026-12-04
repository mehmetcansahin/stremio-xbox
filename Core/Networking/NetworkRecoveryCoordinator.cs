using System;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Networking;

public enum NetworkRecoveryOutcome
{
    Started,
    Throttled,
    NotStreaming,
    Failed,
}

public enum NetworkRecoveryHealth
{
    Inactive,
    Pending,
    Recovered,
    TimedOut,
}

public sealed record NetworkRecoveryResult(
    NetworkRecoveryOutcome Outcome,
    string? ErrorMessage = null);

public sealed class NetworkRecoveryCoordinator
{
    private sealed class SessionThrottleState
    {
        public object SyncRoot { get; } = new();

        public DateTimeOffset? LastAttempt { get; set; }

        public long Generation { get; set; }
    }

    private readonly TimeSpan _minimumInterval;
    private readonly TimeSpan _healthTimeout;
    private readonly SemaphoreSlim _recoveryGate = new(1, 1);
    private readonly object _stateLock = new();
    private readonly SessionThrottleState _sessionThrottle;
    private readonly long _sessionGeneration;
    private DateTimeOffset? _healthDeadline;
    private NetworkRecoveryHealth _health = NetworkRecoveryHealth.Inactive;
    private bool _timeoutReported;

    public NetworkRecoveryCoordinator(TimeSpan minimumInterval, TimeSpan healthTimeout)
        : this(
            minimumInterval,
            healthTimeout,
            new SessionThrottleState(),
            sessionGeneration: 0)
    {
    }

    private NetworkRecoveryCoordinator(
        TimeSpan minimumInterval,
        TimeSpan healthTimeout,
        SessionThrottleState sessionThrottle,
        long sessionGeneration)
    {
        _minimumInterval = minimumInterval;
        _healthTimeout = healthTimeout;
        _sessionThrottle = sessionThrottle;
        _sessionGeneration = sessionGeneration;
    }

    public NetworkRecoveryCoordinator CreateSuccessor()
    {
        long successorGeneration;
        lock (_sessionThrottle.SyncRoot)
        {
            if (_sessionGeneration != _sessionThrottle.Generation)
            {
                throw new InvalidOperationException(
                    "Only the active network recovery coordinator can create a successor.");
            }

            successorGeneration = checked(_sessionThrottle.Generation + 1);
            _sessionThrottle.Generation = successorGeneration;
        }

        return new NetworkRecoveryCoordinator(
            _minimumInterval,
            _healthTimeout,
            _sessionThrottle,
            successorGeneration);
    }

    public async Task<NetworkRecoveryResult> TryRecoverAsync(
        bool isStreaming,
        DateTimeOffset now,
        Func<CancellationToken, Task<bool>> refreshAsync,
        CancellationToken cancellationToken)
    {
        if (!isStreaming)
        {
            return new NetworkRecoveryResult(NetworkRecoveryOutcome.NotStreaming);
        }

        if (!await _recoveryGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return new NetworkRecoveryResult(NetworkRecoveryOutcome.Throttled);
        }

        try
        {
            lock (_sessionThrottle.SyncRoot)
            {
                if (_sessionGeneration != _sessionThrottle.Generation)
                {
                    return new NetworkRecoveryResult(NetworkRecoveryOutcome.Throttled);
                }

                if (_sessionThrottle.LastAttempt is not null &&
                    now - _sessionThrottle.LastAttempt.Value < _minimumInterval)
                {
                    BeginHealthEvaluation(now);
                    return new NetworkRecoveryResult(NetworkRecoveryOutcome.Throttled);
                }
            }

            BeginHealthEvaluation(now);
            bool started = await refreshAsync(cancellationToken).ConfigureAwait(false);
            if (!started)
            {
                return new NetworkRecoveryResult(NetworkRecoveryOutcome.Failed);
            }

            lock (_sessionThrottle.SyncRoot)
            {
                if (_sessionGeneration == _sessionThrottle.Generation)
                    _sessionThrottle.LastAttempt = now;
            }

            return new NetworkRecoveryResult(NetworkRecoveryOutcome.Started);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            EndHealthEvaluationWithoutWork();
            throw;
        }
        catch (Exception exception)
        {
            return new NetworkRecoveryResult(NetworkRecoveryOutcome.Failed, exception.Message);
        }
        finally
        {
            _recoveryGate.Release();
        }
    }

    public NetworkRecoveryHealth Evaluate(
        DateTimeOffset now,
        int connectedPeers,
        long downloadBytesPerSecond)
    {
        lock (_stateLock)
        {
            if (_health == NetworkRecoveryHealth.Inactive)
            {
                return NetworkRecoveryHealth.Inactive;
            }

            if (connectedPeers > 0 || downloadBytesPerSecond > 0)
            {
                _health = NetworkRecoveryHealth.Recovered;
                return _health;
            }

            if (_health == NetworkRecoveryHealth.Recovered)
            {
                return _health;
            }

            if (_healthDeadline is not null && now >= _healthDeadline.Value)
            {
                if (!_timeoutReported)
                {
                    _timeoutReported = true;
                    _health = NetworkRecoveryHealth.TimedOut;
                    return _health;
                }

                _health = NetworkRecoveryHealth.Pending;
            }

            return _health;
        }
    }

    public void Reset()
    {
        lock (_sessionThrottle.SyncRoot)
        {
            if (_sessionGeneration == _sessionThrottle.Generation)
                _sessionThrottle.LastAttempt = null;
        }

        lock (_stateLock)
        {
            _healthDeadline = null;
            _health = NetworkRecoveryHealth.Inactive;
            _timeoutReported = false;
        }
    }

    private void BeginHealthEvaluation(DateTimeOffset now)
    {
        lock (_stateLock)
        {
            _healthDeadline = now + _healthTimeout;
            _health = NetworkRecoveryHealth.Pending;
            _timeoutReported = false;
        }
    }

    private void EndHealthEvaluationWithoutWork()
    {
        lock (_stateLock)
        {
            _healthDeadline = null;
            _health = NetworkRecoveryHealth.Inactive;
            _timeoutReported = false;
        }
    }
}
