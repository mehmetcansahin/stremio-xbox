using System;
using System.ComponentModel;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Diagnostics;
using Stremio.Images;

namespace Stremio;

internal static partial class NativeImageDownloader
{
    private const uint MaxResponseBytes = 16 * 1024 * 1024;
    private const uint ErrorOperationAborted = 995;
    private const uint CurlErrorMarker = 0xE1000000;
    private const uint CurlErrorMask = 0x00FFFFFF;

    public static Task<byte[]> GetBytesAsync(
        Uri uri,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(uri);
        uri = RemoteImageAddress.ToHttps(uri);
        if (!string.Equals(
                uri.Scheme,
                Uri.UriSchemeHttps,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                "Only HTTPS image requests are supported.",
                nameof(uri));
        }

        // NativeAOT/UWP proved unreliable when one logical request crossed the
        // managed/native boundary repeatedly for status polling. Run libcurl,
        // status propagation and result copy in one native call on a worker.
        return Task.Run(
            () => Download(uri, cancellationToken),
            CancellationToken.None);
    }

    private static byte[] Download(
        Uri uri,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
#if DEBUG
        DebugNetworkTrace.TryAppend(
            $"Native image request starting: {QaDiagnosticRedaction.DescribeEndpoint(uri)}");
#endif

        IntPtr cancellationFlag = Marshal.AllocHGlobal(sizeof(int));
        Marshal.WriteInt32(cancellationFlag, 0);
        try
        {
            using CancellationTokenRegistration registration =
                cancellationToken.Register(
                    static state => Marshal.WriteInt32((IntPtr)state!, 1),
                    cancellationFlag);
            IntPtr responseData = IntPtr.Zero;
            try
            {
                int succeeded = StremioImageDownload(
                    uri.AbsoluteUri,
                    cancellationFlag,
                    out responseData,
                    out uint responseSize,
                    out uint error);

                cancellationToken.ThrowIfCancellationRequested();
                if (succeeded == 0)
                    throw CreateFailureException(error);
                if (responseData == IntPtr.Zero ||
                    responseSize == 0 ||
                    responseSize > MaxResponseBytes)
                {
                    throw new HttpRequestException(
                        "The native image response size was invalid.");
                }

                byte[] buffer = GC.AllocateUninitializedArray<byte>(
                    checked((int)responseSize));
                Marshal.Copy(
                    responseData,
                    buffer,
                    0,
                    checked((int)responseSize));
#if DEBUG
                DebugNetworkTrace.TryAppend(
                    $"Native image completed: bytes={responseSize} " +
                    $"host={uri.DnsSafeHost}");
#endif
                return buffer;
            }
            finally
            {
                if (responseData != IntPtr.Zero)
                    StremioImageFree(responseData);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(cancellationFlag);
        }
    }

    private static Exception CreateFailureException(uint error)
    {
        if (error == ErrorOperationAborted)
            return new OperationCanceledException("The native image request was cancelled.");

        if ((error & ~CurlErrorMask) == CurlErrorMarker)
        {
            uint curlCode = error & CurlErrorMask;
            string message = curlCode switch
            {
                6 => "The image host could not be resolved.",
                7 => "The image host could not be reached.",
                28 => "The image request timed out.",
                35 => "The image TLS handshake failed.",
                42 => "The image request was aborted.",
                56 => "The image connection failed while receiving data.",
                60 => "The image host certificate could not be verified.",
                _ => $"The native image request failed (libcurl {curlCode}).",
            };
            return new HttpRequestException(message);
        }

        return new HttpRequestException(
            $"The native image request failed with Windows error {error}: " +
            new Win32Exception(unchecked((int)error)).Message);
    }

    [LibraryImport(
        "Stremio.NativeImage.dll",
        EntryPoint = "StremioImageDownload",
        StringMarshalling = StringMarshalling.Utf16)]
    private static partial int StremioImageDownload(
        string url,
        IntPtr cancellationFlag,
        out IntPtr responseData,
        out uint responseSize,
        out uint error);

    [LibraryImport(
        "Stremio.NativeImage.dll",
        EntryPoint = "StremioImageFree")]
    private static partial void StremioImageFree(IntPtr responseData);
}
