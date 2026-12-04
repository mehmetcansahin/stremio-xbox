using System;
using System.Threading.Tasks;

namespace Stremio.Torrents;

internal sealed record TorrentShutdownCleanupResult<TSession, TStorage>(
    TSession? RetainedSession,
    TStorage? RetainedStorage,
    Exception? Error)
    where TSession : class
    where TStorage : class;

internal static class TorrentShutdownCoordinator
{
    private const int SessionDisposeAttempts = 2;

    public static async Task<TorrentShutdownCleanupResult<TSession, TStorage>>
        CleanupAsync<TSession, TStorage>(
            TSession? session,
            TStorage? storage,
            Func<TSession, Task> disposeSessionAsync,
            Func<TStorage, Task> disposeStorageAsync)
        where TSession : class
        where TStorage : class
    {
        ArgumentNullException.ThrowIfNull(disposeSessionAsync);
        ArgumentNullException.ThrowIfNull(disposeStorageAsync);

        Exception? cleanupError = null;
        if (session is not null)
        {
            TSession currentSession = session;
            for (int attempt = 0; attempt < SessionDisposeAttempts; attempt++)
            {
                try
                {
                    await disposeSessionAsync(currentSession).ConfigureAwait(false);
                    session = null;
                    cleanupError = null;
                    break;
                }
                catch (Exception error)
                {
                    cleanupError = error;
                }
            }

            if (session is not null)
            {
                return new TorrentShutdownCleanupResult<TSession, TStorage>(
                    session,
                    storage,
                    cleanupError);
            }
        }

        if (storage is not null)
        {
            try
            {
                await disposeStorageAsync(storage).ConfigureAwait(false);
                storage = null;
            }
            catch (Exception error)
            {
                cleanupError = error;
            }
        }

        return new TorrentShutdownCleanupResult<TSession, TStorage>(
            session,
            storage,
            cleanupError);
    }
}
