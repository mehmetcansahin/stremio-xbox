#include <winsock2.h>
#include <windows.h>
#include <wincrypt.h>
#include <objbase.h>

#include <curl/curl.h>
#include <openssl/ssl.h>
#include <openssl/x509.h>

#include <atomic>
#include <cstring>
#include <cstdint>
#include <limits>
#include <memory>
#include <mutex>
#include <string>
#include <utility>
#include <vector>

#pragma comment(lib, "crypt32.lib")
#pragma comment(lib, "libcrypto.lib")
#pragma comment(lib, "libssl.lib")

namespace
{
    constexpr std::uint32_t Pending = 0;
    constexpr std::uint32_t Completed = 1;
    constexpr std::uint32_t Failed = 2;
    constexpr std::size_t MaxResponseBytes = 16u * 1024u * 1024u;

    struct Request final
    {
        explicit Request(
            std::wstring requestedUrl,
            volatile LONG* requestedCancellationFlag = nullptr)
            : url(std::move(requestedUrl)),
              cancellationFlag(requestedCancellationFlag)
        {
        }

        bool IsCancelled() const noexcept
        {
            return cancellationFlag != nullptr &&
                InterlockedCompareExchange(cancellationFlag, 0, 0) != 0;
        }

        std::wstring url;
        std::mutex mutex;
        std::vector<std::uint8_t> bytes;
        std::atomic<std::uint32_t> status{Pending};
        std::atomic<std::uint32_t> error{ERROR_SUCCESS};
        volatile LONG* cancellationFlag = nullptr;
    };

    class CurlHandle final
    {
    public:
        CurlHandle() noexcept : value_(curl_easy_init()) {}
        CurlHandle(const CurlHandle&) = delete;
        CurlHandle& operator=(const CurlHandle&) = delete;
        ~CurlHandle()
        {
            if (value_ != nullptr)
            {
                curl_easy_cleanup(value_);
            }
        }

        CURL* get() const noexcept { return value_; }
        explicit operator bool() const noexcept { return value_ != nullptr; }

    private:
        CURL* value_ = nullptr;
    };

    class CurlHeaders final
    {
    public:
        CurlHeaders() noexcept = default;
        CurlHeaders(const CurlHeaders&) = delete;
        CurlHeaders& operator=(const CurlHeaders&) = delete;
        ~CurlHeaders()
        {
            if (value_ != nullptr)
            {
                curl_slist_free_all(value_);
            }
        }

        bool append(const char* header) noexcept
        {
            curl_slist* replacement = curl_slist_append(value_, header);
            if (replacement == nullptr)
            {
                return false;
            }
            value_ = replacement;
            return true;
        }

        curl_slist* get() const noexcept { return value_; }

    private:
        curl_slist* value_ = nullptr;
    };

    struct ResponseBuffer final
    {
        std::vector<std::uint8_t> bytes;
        bool tooLarge = false;
        bool allocationFailed = false;
    };

    std::once_flag curlInitializationFlag;
    CURLcode curlInitializationResult = CURLE_FAILED_INIT;

    void InitializeCurl() noexcept
    {
        curlInitializationResult = curl_global_init(CURL_GLOBAL_DEFAULT);
    }

    void SetFailure(const std::shared_ptr<Request>& request, DWORD error) noexcept
    {
        request->error.store(
            error == ERROR_SUCCESS ? ERROR_GEN_FAILURE : error,
            std::memory_order_release);
        request->status.store(Failed, std::memory_order_release);
    }

    DWORD CurlError(CURLcode error) noexcept
    {
        // The ABI exposes one uint32 error slot. The high bits distinguish a
        // libcurl CURLcode from a Win32 error produced before libcurl starts.
        return 0xE1000000u | static_cast<DWORD>(error);
    }

    bool Utf8FromWide(const std::wstring& source, std::string& destination) noexcept
    {
        if (source.empty() || source.size() > static_cast<std::size_t>((std::numeric_limits<int>::max)()))
        {
            return false;
        }
        const int required = WideCharToMultiByte(
            CP_UTF8,
            WC_ERR_INVALID_CHARS,
            source.data(),
            static_cast<int>(source.size()),
            nullptr,
            0,
            nullptr,
            nullptr);
        if (required <= 0)
        {
            return false;
        }

        try
        {
            destination.resize(static_cast<std::size_t>(required));
        }
        catch (...)
        {
            return false;
        }
        return WideCharToMultiByte(
            CP_UTF8,
            WC_ERR_INVALID_CHARS,
            source.data(),
            static_cast<int>(source.size()),
            destination.data(),
            required,
            nullptr,
            nullptr) == required;
    }

    std::size_t CurlWriteCallback(
        char* data,
        std::size_t elementSize,
        std::size_t elementCount,
        void* context) noexcept
    {
        auto& response = *static_cast<ResponseBuffer*>(context);
        if (elementSize != 0 &&
            elementCount > (std::numeric_limits<std::size_t>::max)() / elementSize)
        {
            response.tooLarge = true;
            return 0;
        }
        const std::size_t received = elementSize * elementCount;
        if (received > MaxResponseBytes - response.bytes.size())
        {
            response.tooLarge = true;
            return 0;
        }
        try
        {
            const auto* first = reinterpret_cast<const std::uint8_t*>(data);
            response.bytes.insert(response.bytes.end(), first, first + received);
            return received;
        }
        catch (...)
        {
            response.allocationFailed = true;
            return 0;
        }
    }

    int CurlProgressCallback(
        void* context,
        curl_off_t,
        curl_off_t,
        curl_off_t,
        curl_off_t) noexcept
    {
        const auto* request = static_cast<Request*>(context);
        return request != nullptr && request->IsCancelled()
            ? 1
            : 0;
    }

    bool SetCurlOption(CURL* handle, CURLoption option, long value) noexcept
    {
        return curl_easy_setopt(handle, option, value) == CURLE_OK;
    }

    bool SetCurlOption(CURL* handle, CURLoption option, const char* value) noexcept
    {
        return curl_easy_setopt(handle, option, value) == CURLE_OK;
    }

    PCCERT_CONTEXT CreateWindowsCertificateContext(X509* certificate) noexcept
    {
        if (certificate == nullptr)
        {
            return nullptr;
        }

        const int encodedLength = i2d_X509(certificate, nullptr);
        if (encodedLength <= 0)
        {
            return nullptr;
        }

        try
        {
            std::vector<unsigned char> encoded(
                static_cast<std::size_t>(encodedLength));
            unsigned char* destination = encoded.data();
            if (i2d_X509(certificate, &destination) != encodedLength)
            {
                return nullptr;
            }
            return CertCreateCertificateContext(
                X509_ASN_ENCODING,
                encoded.data(),
                static_cast<DWORD>(encoded.size()));
        }
        catch (...)
        {
            return nullptr;
        }
    }

    int VerifyWithWindowsTrustStore(
        X509_STORE_CTX* opensslContext,
        void*) noexcept
    {
        PCCERT_CONTEXT leaf = nullptr;
        HCERTSTORE intermediates = nullptr;
        PCCERT_CHAIN_CONTEXT chain = nullptr;
        bool trusted = false;

        try
        {
            leaf = CreateWindowsCertificateContext(
                X509_STORE_CTX_get0_cert(opensslContext));
            intermediates = CertOpenStore(
                CERT_STORE_PROV_MEMORY,
                X509_ASN_ENCODING,
                0,
                CERT_STORE_CREATE_NEW_FLAG,
                nullptr);
            if (leaf == nullptr || intermediates == nullptr)
            {
                goto cleanup;
            }

            STACK_OF(X509)* untrusted =
                X509_STORE_CTX_get0_untrusted(opensslContext);
            const int untrustedCount = untrusted == nullptr
                ? 0
                : sk_X509_num(untrusted);
            for (int index = 0; index < untrustedCount; ++index)
            {
                PCCERT_CONTEXT intermediate = CreateWindowsCertificateContext(
                    sk_X509_value(untrusted, index));
                if (intermediate == nullptr)
                {
                    goto cleanup;
                }
                const BOOL added = CertAddCertificateContextToStore(
                    intermediates,
                    intermediate,
                    CERT_STORE_ADD_USE_EXISTING,
                    nullptr);
                CertFreeCertificateContext(intermediate);
                if (!added)
                {
                    goto cleanup;
                }
            }

            LPSTR requestedUsage[] = {
                const_cast<LPSTR>(szOID_PKIX_KP_SERVER_AUTH),
            };
            CERT_CHAIN_PARA chainParameters{};
            chainParameters.cbSize = sizeof(chainParameters);
            chainParameters.RequestedUsage.dwType = USAGE_MATCH_TYPE_AND;
            chainParameters.RequestedUsage.Usage.cUsageIdentifier = ARRAYSIZE(requestedUsage);
            chainParameters.RequestedUsage.Usage.rgpszUsageIdentifier = requestedUsage;
            if (!CertGetCertificateChain(
                    nullptr,
                    leaf,
                    nullptr,
                    intermediates,
                    &chainParameters,
                    CERT_CHAIN_CACHE_ONLY_URL_RETRIEVAL,
                    nullptr,
                    &chain))
            {
                goto cleanup;
            }

            SSL_EXTRA_CERT_CHAIN_POLICY_PARA sslParameters{};
            sslParameters.cbSize = sizeof(sslParameters);
            sslParameters.dwAuthType = AUTHTYPE_SERVER;
            CERT_CHAIN_POLICY_PARA policyParameters{};
            policyParameters.cbSize = sizeof(policyParameters);
            policyParameters.pvExtraPolicyPara = &sslParameters;
            CERT_CHAIN_POLICY_STATUS policyStatus{};
            policyStatus.cbSize = sizeof(policyStatus);
            trusted = CertVerifyCertificateChainPolicy(
                    CERT_CHAIN_POLICY_SSL,
                    chain,
                    &policyParameters,
                    &policyStatus) &&
                policyStatus.dwError == ERROR_SUCCESS;
        }
        catch (...)
        {
            trusted = false;
        }

    cleanup:
        if (chain != nullptr)
        {
            CertFreeCertificateChain(chain);
        }
        if (intermediates != nullptr)
        {
            CertCloseStore(intermediates, 0);
        }
        if (leaf != nullptr)
        {
            CertFreeCertificateContext(leaf);
        }
        X509_STORE_CTX_set_error(
            opensslContext,
            trusted ? X509_V_OK : X509_V_ERR_CERT_REJECTED);
        return trusted ? 1 : 0;
    }

    CURLcode ConfigureSslContext(CURL*, void* context, void*) noexcept
    {
        if (context == nullptr)
        {
            return CURLE_SSL_CERTPROBLEM;
        }
        SSL_CTX_set_cert_verify_callback(
            static_cast<SSL_CTX*>(context),
            VerifyWithWindowsTrustStore,
            nullptr);
        return CURLE_OK;
    }

    void Download(const std::shared_ptr<Request>& request) noexcept
    {
        if (request->IsCancelled())
        {
            SetFailure(request, ERROR_OPERATION_ABORTED);
            return;
        }

        std::string url;
        if (!Utf8FromWide(request->url, url))
        {
            SetFailure(request, GetLastError() == ERROR_SUCCESS
                ? ERROR_INVALID_PARAMETER
                : GetLastError());
            return;
        }
        std::call_once(curlInitializationFlag, InitializeCurl);
        if (curlInitializationResult != CURLE_OK)
        {
            SetFailure(request, CurlError(curlInitializationResult));
            return;
        }

        CurlHandle handle;
        if (!handle)
        {
            SetFailure(request, CurlError(CURLE_FAILED_INIT));
            return;
        }

        CurlHeaders headers;
        if (!headers.append("Accept: image/*,application/octet-stream;q=0.9,*/*;q=0.8"))
        {
            SetFailure(request, ERROR_NOT_ENOUGH_MEMORY);
            return;
        }

        ResponseBuffer response;
        CURL* const curl = handle.get();
        if (!SetCurlOption(curl, CURLOPT_URL, url.c_str()) ||
            !SetCurlOption(curl, CURLOPT_PROTOCOLS_STR, "https") ||
            !SetCurlOption(curl, CURLOPT_REDIR_PROTOCOLS_STR, "https") ||
            !SetCurlOption(curl, CURLOPT_USERAGENT, "Stremio-Xbox/1.0") ||
            !SetCurlOption(curl, CURLOPT_PROXY, "") ||
            !SetCurlOption(curl, CURLOPT_FOLLOWLOCATION, 1L) ||
            !SetCurlOption(curl, CURLOPT_MAXREDIRS, 5L) ||
            !SetCurlOption(curl, CURLOPT_CONNECTTIMEOUT_MS, 8000L) ||
            !SetCurlOption(curl, CURLOPT_TIMEOUT_MS, 20000L) ||
            !SetCurlOption(curl, CURLOPT_NOSIGNAL, 1L) ||
            !SetCurlOption(curl, CURLOPT_SSL_VERIFYPEER, 1L) ||
            !SetCurlOption(curl, CURLOPT_SSL_VERIFYHOST, 2L) ||
            !SetCurlOption(curl, CURLOPT_SSLVERSION, CURL_SSLVERSION_TLSv1_2) ||
            !SetCurlOption(curl, CURLOPT_NOPROGRESS, 0L) ||
            curl_easy_setopt(curl, CURLOPT_SSL_CTX_FUNCTION, ConfigureSslContext) != CURLE_OK ||
            curl_easy_setopt(curl, CURLOPT_HTTPHEADER, headers.get()) != CURLE_OK ||
            curl_easy_setopt(curl, CURLOPT_WRITEFUNCTION, CurlWriteCallback) != CURLE_OK ||
            curl_easy_setopt(curl, CURLOPT_WRITEDATA, &response) != CURLE_OK ||
            curl_easy_setopt(curl, CURLOPT_XFERINFOFUNCTION, CurlProgressCallback) != CURLE_OK ||
            curl_easy_setopt(curl, CURLOPT_XFERINFODATA, request.get()) != CURLE_OK)
        {
            SetFailure(request, CurlError(CURLE_BAD_FUNCTION_ARGUMENT));
            return;
        }

        const CURLcode result = curl_easy_perform(curl);
        if (response.tooLarge)
        {
            SetFailure(request, ERROR_FILE_TOO_LARGE);
            return;
        }
        if (response.allocationFailed)
        {
            SetFailure(request, ERROR_NOT_ENOUGH_MEMORY);
            return;
        }
        if (result != CURLE_OK)
        {
            if (request->IsCancelled())
            {
                SetFailure(request, ERROR_OPERATION_ABORTED);
                return;
            }
            SetFailure(request, CurlError(result));
            return;
        }

        if (request->IsCancelled())
        {
            SetFailure(request, ERROR_OPERATION_ABORTED);
            return;
        }

        long statusCode = 0;
        if (curl_easy_getinfo(curl, CURLINFO_RESPONSE_CODE, &statusCode) != CURLE_OK ||
            statusCode < 200 || statusCode > 299)
        {
            SetFailure(request, ERROR_BAD_NET_RESP);
            return;
        }
        if (response.bytes.empty())
        {
            SetFailure(request, ERROR_HANDLE_EOF);
            return;
        }

        {
            std::lock_guard<std::mutex> lock(request->mutex);
            request->bytes = std::move(response.bytes);
        }
        request->status.store(Completed, std::memory_order_release);
    }

}

extern "C" __declspec(dllexport) int __stdcall
StremioImageDownload(
    const wchar_t* url,
    volatile LONG* cancellationFlag,
    std::uint8_t** responseData,
    std::uint32_t* responseSize,
    std::uint32_t* error) noexcept
{
    if (responseData != nullptr)
    {
        *responseData = nullptr;
    }
    if (responseSize != nullptr)
    {
        *responseSize = 0;
    }
    if (error != nullptr)
    {
        *error = ERROR_SUCCESS;
    }
    if (url == nullptr || *url == L'\0' ||
        responseData == nullptr || responseSize == nullptr || error == nullptr)
    {
        if (error != nullptr)
        {
            *error = ERROR_INVALID_PARAMETER;
        }
        return 0;
    }

    try
    {
        const auto request = std::make_shared<Request>(url, cancellationFlag);
        Download(request);
        *error = request->error.load(std::memory_order_acquire);
        if (request->status.load(std::memory_order_acquire) != Completed)
        {
            return 0;
        }

        std::lock_guard<std::mutex> lock(request->mutex);
        if (request->bytes.empty())
        {
            *error = ERROR_HANDLE_EOF;
            return 0;
        }
        if (request->bytes.size() > MaxResponseBytes ||
            request->bytes.size() > (std::numeric_limits<std::uint32_t>::max)())
        {
            *error = ERROR_FILE_TOO_LARGE;
            return 0;
        }

        auto* allocation = static_cast<std::uint8_t*>(
            CoTaskMemAlloc(request->bytes.size()));
        if (allocation == nullptr)
        {
            *error = ERROR_NOT_ENOUGH_MEMORY;
            return 0;
        }

        memcpy(allocation, request->bytes.data(), request->bytes.size());
        *responseData = allocation;
        *responseSize = static_cast<std::uint32_t>(request->bytes.size());
        return 1;
    }
    catch (...)
    {
        *error = ERROR_NOT_ENOUGH_MEMORY;
        return 0;
    }
}

extern "C" __declspec(dllexport) void __stdcall
StremioImageFree(void* responseData) noexcept
{
    CoTaskMemFree(responseData);
}
