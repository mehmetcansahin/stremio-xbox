using System;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Stremio.Addons;

public enum AddonManifestFailureKind
{
    // The address could not be fetched: DNS, connection, TLS, timeout or a
    // non-success HTTP status.
    Unreachable,

    // The address answered, but not with a Stremio addon manifest.
    InvalidManifest,

    Other,
}

/// <summary>
/// A failed manifest fetch or parse, kept apart from errors raised later by
/// the install itself so the UI never blames the address for those.
/// </summary>
public sealed class AddonManifestFetchException : Exception
{
    public AddonManifestFetchException(AddonManifestFailureKind kind, Exception innerException)
        : base(innerException?.Message, innerException)
    {
        ArgumentNullException.ThrowIfNull(innerException);
        Kind = kind;
    }

    public AddonManifestFailureKind Kind { get; }
}

public static class AddonManifestFailurePolicy
{
    // Classifies a failure of IAddonProtocolClient.GetManifestAsync. Callers
    // handle their own cancellation first; a cancellation that still arrives
    // here is a request timeout.
    public static AddonManifestFailureKind Classify(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception switch
        {
            HttpRequestException or
                TimeoutException or
                OperationCanceledException or
                IOException or
                SocketException => AddonManifestFailureKind.Unreachable,
            FormatException or JsonException => AddonManifestFailureKind.InvalidManifest,
            _ => AddonManifestFailureKind.Other,
        };
    }

    /// <summary>
    /// Fetches and parses a manifest. Any failure except the caller's own
    /// cancellation is rethrown as <see cref="AddonManifestFetchException"/>.
    /// </summary>
    public static async Task<AddonManifest> GetManifestAsync(
        IAddonProtocolClient client,
        Uri manifestUri,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        try
        {
            return await client.GetManifestAsync(manifestUri, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is not OperationCanceledException ||
            !cancellationToken.IsCancellationRequested)
        {
            throw new AddonManifestFetchException(Classify(exception), exception);
        }
    }
}
