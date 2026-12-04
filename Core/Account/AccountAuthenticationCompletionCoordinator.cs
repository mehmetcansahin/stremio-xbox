using System;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Account;

public sealed record AccountAuthenticationCompletion(
    bool IsSynchronized,
    Exception? SynchronizationException);

public static class AccountAuthenticationCompletionCoordinator
{
    public static async Task<AccountAuthenticationCompletion> CompleteAsync(
        Action commitSession,
        Func<CancellationToken, Task> synchronize,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(commitSession);
        ArgumentNullException.ThrowIfNull(synchronize);

        cancellationToken.ThrowIfCancellationRequested();
        commitSession();

        try
        {
            await synchronize(cancellationToken).ConfigureAwait(false);
            return new AccountAuthenticationCompletion(
                IsSynchronized: true,
                SynchronizationException: null);
        }
        catch (Exception exception)
        {
            // The credential and user are already committed. A network failure or
            // cancellation during optional synchronization must not turn a valid
            // login into a second, contradictory authentication attempt.
            return new AccountAuthenticationCompletion(
                IsSynchronized: false,
                SynchronizationException: exception);
        }
    }
}
