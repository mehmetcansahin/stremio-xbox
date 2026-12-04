using System;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Diagnostics;
using Stremio.Networking;

namespace Stremio.Search;

/// <summary>
/// Loads the large Cinemeta feed behind the search suggestions, once and
/// only after the user starts typing. A failed load may start again on the
/// next query; a cancelled one does not.
/// </summary>
/// <remarks>
/// The page calls it on the UI thread. Awaits keep the caller's context, so
/// <see cref="Index"/> is set on the UI thread.
/// </remarks>
internal sealed class StremioLocalSearchFeed
{
    public static readonly Uri FeedUri =
        new("https://cinemeta-catalogs.strem.io/feed.json");

    private readonly IStremioHttpTransport transport;
    private readonly RuntimeDiagnosticSink appendDiagnosticAsync;
    private CancellationTokenSource? cancellation;
    private bool loadStarted;

    public StremioLocalSearchFeed(
        IStremioHttpTransport transport,
        RuntimeDiagnosticSink appendDiagnosticAsync)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(appendDiagnosticAsync);
        this.transport = transport;
        this.appendDiagnosticAsync = appendDiagnosticAsync;
    }

    /// <summary>The suggestion index; null until the feed has loaded.</summary>
    public StremioLocalSearchIndex? Index { get; private set; }

    /// <summary>
    /// Starts loading the feed unless it loaded, is loading, or
    /// <paramref name="cancellationToken"/> (the shell's) is cancelled.
    /// Returns the load, or a completed task when none started.
    /// </summary>
    public Task EnsureStarted(CancellationToken cancellationToken)
    {
        if (loadStarted || Index is not null ||
            cancellationToken.IsCancellationRequested)
        {
            return Task.CompletedTask;
        }

        loadStarted = true;
        return LoadLocalSearchIndexAsync(cancellationToken);
    }

    /// <summary>Cancels a load in flight when the shell stops.</summary>
    public void Cancel()
    {
        cancellation?.Cancel();
        cancellation?.Dispose();
        cancellation = null;
    }

    private async Task LoadLocalSearchIndexAsync(
        CancellationToken cancellationToken)
    {
        cancellation?.Cancel();
        cancellation?.Dispose();
        cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        CancellationToken token = cancellation.Token;
        try
        {
            StremioHttpResponse response = await transport.SendAsync(
                StremioHttpMethod.Get,
                FeedUri,
                jsonContent: null,
                token);
            response.EnsureSuccessStatusCode();
            string localSearchJson = response.Content;
            StremioLocalSearchIndex index = await Task.Run(
                () => StremioLocalSearchIndex.Parse(localSearchJson),
                token);
            Index = index;
            await appendDiagnosticAsync(
                $"Local search index ready: {index.Count} titles",
                exception: null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            loadStarted = false;
            await appendDiagnosticAsync("Local search index failed", exception);
        }
    }
}
