using System;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Stremio.Addons;
using Stremio.Diagnostics;
using Stremio.Networking;

namespace Stremio;

internal sealed partial class WindowsStremioHttpTransport : IStremioHttpTransport
{
    private const int MaxResponseBytes = 16 * 1024 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ConnectionAttemptTimeout = TimeSpan.FromSeconds(6);
    private static readonly BoundedResourceLeaseCache<string, IntPtr> WinHttpSessions =
        new(
            capacity: 8,
            CreateWinHttpSession,
            handle => WinHttpCloseHandle(handle),
            StringComparer.OrdinalIgnoreCase);
    private readonly Action<string>? diagnostic;

    public WindowsStremioHttpTransport(Action<string>? diagnostic = null)
    {
        this.diagnostic = diagnostic;
    }

    public async Task<StremioHttpResponse> SendAsync(
        StremioHttpMethod method,
        Uri uri,
        string? jsonContent,
        CancellationToken cancellationToken)
    {
        WireResponse response = await SendWireWithRetryAsync(
            method, uri, jsonContent, WireBody.JsonDocument, cancellationToken);
        string text = Encoding.UTF8.GetString(response.Content);
        diagnostic?.Invoke(
            $"HTTP text decoded ({text.Length} chars): {QaDiagnosticRedaction.DescribeEndpoint(uri)}");
        return new StremioHttpResponse(response.StatusCode, text);
    }

    // A GET whose body is kept as bytes (subtitle files). It is read to the
    // end: the JSON boundary check would cut a chunked .srt or .ass file at
    // a line that starts with '[' or '{'. WinHTTP follows redirects itself.
    public async Task<StremioHttpBinaryResponse> GetBinaryAsync(
        Uri uri,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        WireResponse response = await SendWireWithRetryAsync(
            StremioHttpMethod.Get,
            uri,
            jsonContent: null,
            new WireBody(Json: false, Math.Min(maximumBytes, MaxResponseBytes)),
            cancellationToken);
        return new StremioHttpBinaryResponse(
            response.StatusCode,
            response.Content,
            response.ContentType);
    }

    private Task<WireResponse> SendWireWithRetryAsync(
        StremioHttpMethod method,
        Uri uri,
        string? jsonContent,
        WireBody body,
        CancellationToken cancellationToken)
    {
        int attempts = method == StremioHttpMethod.Get ? 2 : 1;
        return TimedAttemptRetry.RunAsync(
            attempts,
            RequestTimeout,
            token => StartWireRequestOnDedicatedThread(
                method,
                uri,
                jsonContent,
                body,
                token),
            cancellationToken,
            onRetry: (attempt, exception) => diagnostic?.Invoke(
                $"WinHTTP attempt {attempt} failed; retrying: " +
                $"{QaDiagnosticRedaction.DescribeEndpoint(uri)} ({exception.Message})"),
            onTimeout: attempt => diagnostic?.Invoke(
                $"WinHTTP attempt {attempt} timed out: {QaDiagnosticRedaction.DescribeEndpoint(uri)}"));
    }

    private Task<WireResponse> StartWireRequestOnDedicatedThread(
        StremioHttpMethod method,
        Uri uri,
        string? jsonContent,
        WireBody body,
        CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<WireResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try
            {
                completion.TrySetResult(SendWireOnWorkerThread(
                    method,
                    uri,
                    jsonContent,
                    body,
                    cancellationToken));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                completion.TrySetCanceled(cancellationToken);
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        })
        {
            IsBackground = true,
            Name = $"Stremio HTTP {uri.DnsSafeHost}",
        };
        worker.Start();
        return completion.Task;
    }

    private WireResponse SendWireOnWorkerThread(
        StremioHttpMethod method,
        Uri uri,
        string? jsonContent,
        WireBody body,
        CancellationToken cancellationToken)
    {
        diagnostic?.Invoke($"WinHTTP {method} started: {QaDiagnosticRedaction.DescribeEndpoint(uri)}");
        using var requestCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        requestCancellation.CancelAfter(RequestTimeout);
        CancellationToken requestToken = requestCancellation.Token;
        requestToken.ThrowIfCancellationRequested();
        return SendWithWinHttp(method, uri, jsonContent, body, requestToken);
    }

    private WireResponse SendWithWinHttp(
        StremioHttpMethod method,
        Uri uri,
        string? jsonContent,
        WireBody wireBody,
        CancellationToken cancellationToken)
    {
        BoundedResourceLeaseCache<string, IntPtr>.Lease? sessionLease = null;
        IntPtr connection = IntPtr.Zero;
        IntPtr request = IntPtr.Zero;
        try
        {
            sessionLease = WinHttpSessions.Acquire(uri.DnsSafeHost);
            IntPtr session = sessionLease.Value;
            if (string.Equals(
                    uri.DnsSafeHost,
                    "images.metahub.space",
                    StringComparison.OrdinalIgnoreCase))
            {
                diagnostic?.Invoke("WinHTTP MetaHub session restricted to TLS 1.2");
            }

            cancellationToken.ThrowIfCancellationRequested();
            connection = WinHttpConnect(
                session,
                uri.DnsSafeHost,
                checked((ushort)(uri.IsDefaultPort
                    ? uri.Scheme == "https" ? 443 : 80
                    : uri.Port)),
                reserved: 0);
            ThrowIfInvalidHandle(connection, "WinHttpConnect");

            string verb = method == StremioHttpMethod.Get ? "GET" : "POST";
            uint requestFlags = uri.Scheme == "https" ? WinHttpFlagSecure : 0;
            request = WinHttpOpenRequest(
                connection,
                verb,
                string.IsNullOrWhiteSpace(uri.PathAndQuery) ? "/" : uri.PathAndQuery,
                version: null,
                referrer: null,
                acceptTypes: IntPtr.Zero,
                requestFlags);
            ThrowIfInvalidHandle(request, "WinHttpOpenRequest");
            if (string.Equals(
                    uri.DnsSafeHost,
                    "images.metahub.space",
                    StringComparison.OrdinalIgnoreCase))
            {
                ThrowIfFalse(
                    WinHttpSetOptionPointer(
                        request,
                        WinHttpOptionClientCertContext,
                        IntPtr.Zero,
                        bufferLength: 0),
                    "WinHttpSetOption(NO_CLIENT_CERT_CONTEXT, MetaHub)");
                diagnostic?.Invoke(
                    "WinHTTP MetaHub request declares no client certificate");
            }

            byte[] body = string.IsNullOrEmpty(jsonContent)
                ? []
                : Encoding.UTF8.GetBytes(jsonContent);
            string? headers = body.Length == 0
                ? null
                : "Content-Type: application/json; charset=utf-8\r\n";
            uint headerLength = headers is null ? 0 : uint.MaxValue;
            diagnostic?.Invoke($"WinHTTP request sending: {QaDiagnosticRedaction.DescribeEndpoint(uri)}");
            GCHandle bodyHandle = default;
            try
            {
                IntPtr bodyPointer = IntPtr.Zero;
                if (body.Length > 0)
                {
                    bodyHandle = GCHandle.Alloc(body, GCHandleType.Pinned);
                    bodyPointer = bodyHandle.AddrOfPinnedObject();
                }
                ThrowIfFalse(
                    WinHttpSendRequest(
                        request,
                        headers,
                        headerLength,
                        bodyPointer,
                        checked((uint)body.Length),
                        checked((uint)body.Length),
                        IntPtr.Zero),
                    "WinHttpSendRequest");
            }
            finally
            {
                if (bodyHandle.IsAllocated)
                    bodyHandle.Free();
            }
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfFalse(WinHttpReceiveResponse(request, IntPtr.Zero), "WinHttpReceiveResponse");

            uint statusCode = 0;
            uint statusCodeSize = sizeof(uint);
            uint headerIndex = 0;
            ThrowIfFalse(
                WinHttpQueryHeaders(
                    request,
                    WinHttpQueryStatusCode | WinHttpQueryFlagNumber,
                    IntPtr.Zero,
                    out statusCode,
                    ref statusCodeSize,
                    ref headerIndex),
                "WinHttpQueryHeaders(status)");
            diagnostic?.Invoke(
                $"WinHTTP headers received ({statusCode}): {QaDiagnosticRedaction.DescribeEndpoint(uri)}");
            uint contentLength = 0;
            uint contentLengthSize = sizeof(uint);
            uint contentLengthIndex = 0;
            bool hasContentLength = WinHttpQueryHeaders(
                request,
                WinHttpQueryContentLength | WinHttpQueryFlagNumber,
                IntPtr.Zero,
                out contentLength,
                ref contentLengthSize,
                ref contentLengthIndex);
            if (hasContentLength && contentLength > wireBody.MaximumBytes)
                throw new HttpRequestException("The Stremio response exceeded the size limit.");
            diagnostic?.Invoke(hasContentLength
                ? $"WinHTTP content length: {contentLength} bytes"
                : "WinHTTP content length is unspecified");
            string? contentType = wireBody.Json ? null : QueryContentType(request);

            using var content = new MemoryStream();
            var jsonBoundary = new JsonBodyBoundaryDetector();
            byte[]? limitedCatalogContent = null;
            while (!hasContentLength || content.Length < contentLength)
            {
                cancellationToken.ThrowIfCancellationRequested();
                byte[] buffer = new byte[8 * 1024];
                uint bytesRead;
                GCHandle bufferHandle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
                try
                {
                    ThrowIfFalse(
                        WinHttpReadData(
                            request,
                            bufferHandle.AddrOfPinnedObject(),
                            checked((uint)buffer.Length),
                            out bytesRead),
                        "WinHttpReadData");
                }
                finally
                {
                    bufferHandle.Free();
                }
                if (bytesRead == 0)
                    break;
                if (content.Length + bytesRead > wireBody.MaximumBytes)
                    throw new HttpRequestException("The Stremio response exceeded the size limit.");
                content.Write(buffer, 0, checked((int)bytesRead));
                if (!wireBody.Json)
                    continue;
                bool jsonComplete = jsonBoundary.Append(
                    buffer.AsSpan(0, checked((int)bytesRead)));
                if (IsPagedCatalogUri(uri) &&
                    JsonCatalogPageLimiter.TryLimit(
                        content.GetBuffer().AsSpan(0, checked((int)content.Length)),
                        StremioCatalogPagination.PageSize,
                        out limitedCatalogContent))
                {
                    diagnostic?.Invoke(
                        $"WinHTTP catalog page completed at {limitedCatalogContent!.Length} bytes");
                    break;
                }
                if (!hasContentLength && jsonComplete)
                {
                    diagnostic?.Invoke(
                        $"WinHTTP JSON boundary reached at {content.Length} bytes");
                    break;
                }
            }

            byte[] responseBytes = limitedCatalogContent ?? content.ToArray();
            diagnostic?.Invoke(
                $"WinHTTP body received ({responseBytes.Length} bytes): " +
                $"{QaDiagnosticRedaction.DescribeEndpoint(uri)}");
            return new WireResponse(
                checked((int)statusCode),
                responseBytes,
                contentType);
        }
        finally
        {
            if (request != IntPtr.Zero)
            {
                diagnostic?.Invoke("WinHTTP request handle closing");
                WinHttpCloseHandle(request);
                diagnostic?.Invoke("WinHTTP request handle closed");
            }
            if (connection != IntPtr.Zero)
            {
                diagnostic?.Invoke("WinHTTP connection handle closing");
                WinHttpCloseHandle(connection);
                diagnostic?.Invoke("WinHTTP connection handle closed");
            }
            sessionLease?.Dispose();
        }
    }

    private static IntPtr CreateWinHttpSession(string host)
    {
        IntPtr created = WinHttpOpen(
            "Stremio-Xbox/1.0",
            WinHttpAccessTypeAutomaticProxy,
            proxyName: null,
            proxyBypass: null,
            flags: 0);
        ThrowIfInvalidHandle(created, "WinHttpOpen");
        try
        {
            ThrowIfFalse(
                WinHttpSetTimeouts(
                    created,
                    checked((int)ConnectionAttemptTimeout.TotalMilliseconds),
                    checked((int)ConnectionAttemptTimeout.TotalMilliseconds),
                    checked((int)ConnectionAttemptTimeout.TotalMilliseconds),
                    checked((int)RequestTimeout.TotalMilliseconds)),
                "WinHttpSetTimeouts");
            uint decompression = WinHttpDecompressionFlagAll;
            ThrowIfFalse(
                WinHttpSetOption(
                    created,
                    WinHttpOptionDecompression,
                    ref decompression,
                    sizeof(uint)),
                "WinHttpSetOption(DECOMPRESSION)");
            uint enableIpv6FastFallback = 1;
            ThrowIfFalse(
                WinHttpSetOption(
                    created,
                    WinHttpOptionIpv6FastFallback,
                    ref enableIpv6FastFallback,
                    sizeof(uint)),
                "WinHttpSetOption(IPV6_FAST_FALLBACK)");
            if (string.Equals(
                    host,
                    "images.metahub.space",
                    StringComparison.OrdinalIgnoreCase))
            {
                uint secureProtocols = WinHttpFlagSecureProtocolTls12;
                ThrowIfFalse(
                    WinHttpSetOption(
                        created,
                        WinHttpOptionSecureProtocols,
                        ref secureProtocols,
                        sizeof(uint)),
                    "WinHttpSetOption(SECURE_PROTOCOLS=TLS1.2, MetaHub)");
            }
            return created;
        }
        catch
        {
            WinHttpCloseHandle(created);
            throw;
        }
    }

    // A missing header, or one longer than the buffer, leaves the type unknown.
    private static string? QueryContentType(IntPtr request)
    {
        char[] buffer = new char[256];
        uint length = checked((uint)(buffer.Length * sizeof(char)));
        uint index = 0;
        GCHandle bufferHandle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            if (!WinHttpQueryHeadersText(
                    request,
                    WinHttpQueryContentType,
                    IntPtr.Zero,
                    bufferHandle.AddrOfPinnedObject(),
                    ref length,
                    ref index))
            {
                return null;
            }
        }
        finally
        {
            bufferHandle.Free();
        }
        return new string(buffer, 0, checked((int)(length / sizeof(char))));
    }

    private static bool IsPagedCatalogUri(Uri uri) =>
        string.Equals(
            uri.DnsSafeHost,
            "cinemeta-catalogs.strem.io",
            StringComparison.OrdinalIgnoreCase) &&
        uri.AbsolutePath.StartsWith("/top/catalog/", StringComparison.OrdinalIgnoreCase);

    private sealed class JsonBodyBoundaryDetector
    {
        private bool started;
        private bool inString;
        private bool escaping;
        private int depth;

        public bool Append(ReadOnlySpan<byte> bytes)
        {
            for (int index = 0; index < bytes.Length; index++)
            {
                byte value = bytes[index];
                if (!started)
                {
                    if (value is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
                        continue;
                    if (value is not (byte)'{' and not (byte)'[')
                        return false;
                    started = true;
                    depth = 1;
                    continue;
                }

                if (inString)
                {
                    if (escaping)
                    {
                        escaping = false;
                        continue;
                    }
                    if (value == (byte)'\\')
                    {
                        escaping = true;
                        continue;
                    }
                    if (value == (byte)'"')
                        inString = false;
                    continue;
                }

                if (value == (byte)'"')
                {
                    inString = true;
                    continue;
                }
                if (value is (byte)'{' or (byte)'[')
                    depth++;
                else if (value is (byte)'}' or (byte)']')
                {
                    depth--;
                    if (depth == 0)
                        return true;
                }
            }
            return false;
        }
    }

    private const uint WinHttpAccessTypeAutomaticProxy = 4;
    private const uint WinHttpFlagSecure = 0x00800000;
    private const uint WinHttpOptionClientCertContext = 47;
    private const uint WinHttpOptionSecureProtocols = 84;
    private const uint WinHttpOptionDecompression = 118;
    private const uint WinHttpOptionIpv6FastFallback = 140;
    private const uint WinHttpFlagSecureProtocolTls12 = 0x00000800;
    private const uint WinHttpQueryContentType = 1;
    private const uint WinHttpQueryStatusCode = 19;
    private const uint WinHttpQueryContentLength = 5;
    private const uint WinHttpQueryFlagNumber = 0x20000000;
    private const uint WinHttpDecompressionFlagAll = 0x00000001 | 0x00000002;

    private static void ThrowIfInvalidHandle(IntPtr handle, string operation)
    {
        if (handle == IntPtr.Zero)
            throw CreateWinHttpException(operation);
    }

    private static void ThrowIfFalse(bool succeeded, string operation)
    {
        if (!succeeded)
            throw CreateWinHttpException(operation);
    }

    private static HttpRequestException CreateWinHttpException(string operation)
    {
        int error = Marshal.GetLastWin32Error();
        return new HttpRequestException(
            $"{operation} failed with WinHTTP error {error}: " +
            new Win32Exception(error).Message);
    }

    [LibraryImport(
        "winhttp.dll",
        EntryPoint = "WinHttpOpen",
        StringMarshalling = StringMarshalling.Utf16,
        SetLastError = true)]
    private static partial IntPtr WinHttpOpen(
        string userAgent,
        uint accessType,
        string? proxyName,
        string? proxyBypass,
        uint flags);

    [LibraryImport("winhttp.dll", EntryPoint = "WinHttpSetTimeouts", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinHttpSetTimeouts(
        IntPtr session,
        int resolveTimeout,
        int connectTimeout,
        int sendTimeout,
        int receiveTimeout);

    [LibraryImport(
        "winhttp.dll",
        EntryPoint = "WinHttpConnect",
        StringMarshalling = StringMarshalling.Utf16,
        SetLastError = true)]
    private static partial IntPtr WinHttpConnect(
        IntPtr session,
        string serverName,
        ushort serverPort,
        uint reserved);

    [LibraryImport(
        "winhttp.dll",
        EntryPoint = "WinHttpOpenRequest",
        StringMarshalling = StringMarshalling.Utf16,
        SetLastError = true)]
    private static partial IntPtr WinHttpOpenRequest(
        IntPtr connection,
        string verb,
        string objectName,
        string? version,
        string? referrer,
        IntPtr acceptTypes,
        uint flags);

    [LibraryImport("winhttp.dll", EntryPoint = "WinHttpSetOption", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinHttpSetOption(
        IntPtr handle,
        uint option,
        ref uint buffer,
        uint bufferLength);

    [LibraryImport("winhttp.dll", EntryPoint = "WinHttpSetOption", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinHttpSetOptionPointer(
        IntPtr handle,
        uint option,
        IntPtr buffer,
        uint bufferLength);

    [LibraryImport(
        "winhttp.dll",
        EntryPoint = "WinHttpSendRequest",
        StringMarshalling = StringMarshalling.Utf16,
        SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinHttpSendRequest(
        IntPtr request,
        string? headers,
        uint headersLength,
        IntPtr optionalData,
        uint optionalLength,
        uint totalLength,
        IntPtr context);

    [LibraryImport("winhttp.dll", EntryPoint = "WinHttpReceiveResponse", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinHttpReceiveResponse(
        IntPtr request,
        IntPtr reserved);

    [LibraryImport("winhttp.dll", EntryPoint = "WinHttpQueryHeaders", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinHttpQueryHeaders(
        IntPtr request,
        uint infoLevel,
        IntPtr name,
        out uint buffer,
        ref uint bufferLength,
        ref uint index);

    [LibraryImport("winhttp.dll", EntryPoint = "WinHttpQueryHeaders", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinHttpQueryHeadersText(
        IntPtr request,
        uint infoLevel,
        IntPtr name,
        IntPtr buffer,
        ref uint bufferLength,
        ref uint index);

    [LibraryImport("winhttp.dll", EntryPoint = "WinHttpReadData", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinHttpReadData(
        IntPtr request,
        IntPtr buffer,
        uint bytesToRead,
        out uint bytesRead);

    [LibraryImport("winhttp.dll", EntryPoint = "WinHttpCloseHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinHttpCloseHandle(IntPtr handle);

    // Json: stop at the end of the JSON document or catalog page. The
    // Content-Type header is only read for bodies kept as bytes.
    private readonly record struct WireBody(bool Json, int MaximumBytes)
    {
        public static WireBody JsonDocument => new(Json: true, MaxResponseBytes);
    }

    private sealed record WireResponse(
        int StatusCode,
        byte[] Content,
        string? ContentType);
}
