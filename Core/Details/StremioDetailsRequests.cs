using System.Threading;

namespace Stremio.Details;

/// <summary>
/// Which of the details page's requests are current. Opening a title begins
/// a details request, linked to the shell's cancellation; the title's
/// details, rating and source loads share it. Opening another title
/// cancels the one before, and closing the details cancels it. Each source
/// list load also takes a generation, which opening or closing the details
/// and going back to the episode picker move on, so a source list that
/// arrives late is dropped. A request that begins while the shell's
/// startup restore runs is marked, so the page can load again what it
/// loaded without the user's addons and account.
/// </summary>
/// <remarks>The page calls it on the UI thread.</remarks>
internal sealed class StremioDetailsRequests
{
    private CancellationTokenSource? current;
    private int streamGeneration;
    private bool startupRestoreRunning;
    private bool currentBeganDuringStartupRestore;

    /// <summary>
    /// The open details' request source, or null before the first title
    /// opens and after the shell stops.
    /// </summary>
    public CancellationTokenSource? Current => current;

    /// <summary>
    /// The open details' token, or <see cref="CancellationToken.None"/>
    /// when there is no request.
    /// </summary>
    public CancellationToken Token => current?.Token ?? CancellationToken.None;

    /// <summary>
    /// Opens a title: cancels and releases the request before it and
    /// returns the next one, linked to <paramref name="shellToken"/> when
    /// that can be cancelled.
    /// </summary>
    public CancellationTokenSource Begin(CancellationToken shellToken)
    {
        current?.Cancel();
        current?.Dispose();
        current = shellToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(shellToken)
            : new CancellationTokenSource();
        currentBeganDuringStartupRestore = startupRestoreRunning;
        return current;
    }

    /// <summary>
    /// Whether <paramref name="request"/> is still the open details' request:
    /// not cancelled, and no other title opened since.
    /// </summary>
    public bool IsCurrent(CancellationTokenSource request) =>
        !request.IsCancellationRequested &&
        ReferenceEquals(current, request);

    /// <summary>
    /// The details closed: cancels the open request. Its source stays until
    /// the next <see cref="Begin"/>.
    /// </summary>
    public void Close() => current?.Cancel();

    /// <summary>
    /// Cancels and releases the open request when the shell stops. The
    /// startup restore stops with the shell.
    /// </summary>
    public void Cancel()
    {
        current?.Cancel();
        current?.Dispose();
        current = null;
        startupRestoreRunning = false;
        currentBeganDuringStartupRestore = false;
    }

    /// <summary>
    /// The shell's startup restore began: the saved addons, the official
    /// manifests, then the account's user, addons and library. A title
    /// opened before it ends finds the built-in addons only and no user.
    /// </summary>
    public void BeginStartupRestore() => startupRestoreRunning = true;

    /// <summary>
    /// The startup restore ended. Returns the open request when it began
    /// during the restore and is still open, so the page loads the title's
    /// rating, sources and meta once more; null otherwise.
    /// </summary>
    public CancellationTokenSource? EndStartupRestore()
    {
        bool beganDuringRestore = currentBeganDuringStartupRestore;
        startupRestoreRunning = false;
        currentBeganDuringStartupRestore = false;
        return beganDuringRestore && current is { IsCancellationRequested: false }
            ? current
            : null;
    }

    /// <summary>Starts a source list load and returns its generation.</summary>
    public int BeginStreams() => ++streamGeneration;

    /// <summary>Drops the source list load in flight.</summary>
    public void InvalidateStreams() => streamGeneration++;

    /// <summary>
    /// Whether the source list load of <paramref name="generation"/> is
    /// still the latest and <paramref name="cancellationToken"/> is not
    /// cancelled.
    /// </summary>
    public bool IsCurrentStreams(int generation, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested &&
        generation == streamGeneration;
}
