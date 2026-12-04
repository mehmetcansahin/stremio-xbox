using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Torrents;

internal sealed class HttpExactSourceMetadataDownloader
    : IExactSourceMetadataDownloader
{
    internal const int DefaultMaxMetadataBytes = 4 * 1024 * 1024;
    internal static readonly TimeSpan DefaultRequestTimeout =
        TimeSpan.FromSeconds(45);
    private static readonly HttpClient SharedClient = new();
    private readonly HttpClient client;
    private readonly int maxMetadataBytes;
    private readonly TimeSpan requestTimeout;

    public HttpExactSourceMetadataDownloader()
        : this(SharedClient, DefaultMaxMetadataBytes, DefaultRequestTimeout)
    {
    }

    internal HttpExactSourceMetadataDownloader(
        HttpClient client,
        int maxMetadataBytes,
        TimeSpan requestTimeout)
    {
        this.client = client;
        this.maxMetadataBytes = maxMetadataBytes;
        this.requestTimeout = requestTimeout;
    }

    public async Task<ReadOnlyMemory<byte>?> TryDownloadAsync(
        Uri source,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        timeout.CancelAfter(requestTimeout);
        CancellationToken requestCancellationToken = timeout.Token;

        try
        {
            using HttpResponseMessage response = await client
                .GetAsync(
                    source,
                    HttpCompletionOption.ResponseHeadersRead,
                    requestCancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            if (response.Content.Headers.ContentLength > maxMetadataBytes)
                return null;

            await using Stream content = await response.Content
                .ReadAsStreamAsync(requestCancellationToken)
                .ConfigureAwait(false);
            using var metadata =
                new MemoryStream(Math.Min(maxMetadataBytes, 64 * 1024));
            byte[] buffer = new byte[16 * 1024];

            while (true)
            {
                int bytesRead = await content
                    .ReadAsync(buffer.AsMemory(), requestCancellationToken)
                    .ConfigureAwait(false);
                if (bytesRead == 0)
                    break;
                if (metadata.Length + bytesRead > maxMetadataBytes)
                    return null;

                await metadata
                    .WriteAsync(
                        buffer.AsMemory(0, bytesRead),
                        requestCancellationToken)
                    .ConfigureAwait(false);
            }

            return metadata.ToArray();
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (IOException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }
}
