using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Networking;

public enum StremioHttpMethod
{
    Get,
    Post,
}

public sealed record StremioHttpResponse(
    int StatusCode,
    string Content)
{
    public bool IsSuccessStatusCode => StatusCode is >= 200 and <= 299;

    public void EnsureSuccessStatusCode()
    {
        if (!IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"The HTTP request failed with status code {StatusCode}.",
                inner: null,
                (System.Net.HttpStatusCode)StatusCode);
        }
    }
}

/// <summary>
/// A response body kept as bytes, with the server's Content-Type header
/// (null when the server sent none).
/// </summary>
public sealed record StremioHttpBinaryResponse(
    int StatusCode,
    byte[] Content,
    string? ContentType)
{
    public bool IsSuccessStatusCode => StatusCode is >= 200 and <= 299;
}

public interface IStremioHttpTransport
{
    Task<StremioHttpResponse> SendAsync(
        StremioHttpMethod method,
        Uri uri,
        string? jsonContent,
        CancellationToken cancellationToken);
}
