[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $PackagePath,

    [string] $CertificatePath,

    [string] $ExpectedSha256
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Get-NormalizedThumbprint {
    param([string] $Thumbprint)

    if ([string]::IsNullOrWhiteSpace($Thumbprint)) {
        return ''
    }

    return ($Thumbprint -replace '[^0-9A-Fa-f]', '').ToUpperInvariant()
}

if (-not (Test-Path -LiteralPath $PackagePath -PathType Leaf)) {
    throw "MSIX package was not found at '$PackagePath'."
}

$resolvedPackagePath = (Resolve-Path -LiteralPath $PackagePath).ProviderPath
$actualSha256 = (Get-FileHash -LiteralPath $resolvedPackagePath -Algorithm SHA256).Hash.ToUpperInvariant()
if (-not [string]::IsNullOrWhiteSpace($ExpectedSha256)) {
    $normalizedExpectedSha256 = ($ExpectedSha256 -replace '[^0-9A-Fa-f]', '').ToUpperInvariant()
    if ($normalizedExpectedSha256.Length -ne 64 -or $actualSha256 -ne $normalizedExpectedSha256) {
        throw "MSIX SHA-256 mismatch. Expected '$normalizedExpectedSha256', actual '$actualSha256'."
    }
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
try {
    Add-Type -AssemblyName System.Security.Cryptography.Pkcs -ErrorAction Stop
}
catch {
    # Windows PowerShell 5.1 exposes SignedCms from the .NET Framework
    # System.Security assembly, while PowerShell 7 uses the split Pkcs
    # assembly. Support both hosts so release verification is not shell-
    # dependent.
    Add-Type -AssemblyName System.Security -ErrorAction Stop
    if ($null -eq ('System.Security.Cryptography.Pkcs.SignedCms' -as [type])) {
        throw 'SignedCms is unavailable in both supported PowerShell assembly layouts.'
    }
}

$archive = [System.IO.Compression.ZipFile]::OpenRead($resolvedPackagePath)
try {
    $signatureEntry = $archive.GetEntry('AppxSignature.p7x')
    if ($null -eq $signatureEntry) {
        throw "The package '$resolvedPackagePath' does not contain AppxSignature.p7x."
    }

    $signatureStream = $signatureEntry.Open()
    try {
        $memoryStream = [System.IO.MemoryStream]::new()
        try {
            $signatureStream.CopyTo($memoryStream)
            $signatureBytes = $memoryStream.ToArray()
        }
        finally {
            $memoryStream.Dispose()
        }
    }
    finally {
        $signatureStream.Dispose()
    }
}
finally {
    $archive.Dispose()
}

if ($signatureBytes.Length -le 4) {
    throw 'AppxSignature.p7x is too short to contain a PKCX header and SignedCms payload.'
}

$header = [System.Text.Encoding]::ASCII.GetString($signatureBytes, 0, 4)
if ($header -ne 'PKCX') {
    throw "AppxSignature.p7x has the unexpected header '$header' instead of 'PKCX'."
}

# AppxSignature.p7x is an AppX container: the first four bytes are the PKCX
# discriminator and the remaining bytes are the DER-encoded SignedCms value.
$cmsPayload = [byte[]] $signatureBytes[4..($signatureBytes.Length - 1)]
$signedCms = [System.Security.Cryptography.Pkcs.SignedCms]::new()
$signedCms.Decode($cmsPayload)
$signedCms.CheckSignature($true)

if ($signedCms.SignerInfos.Count -ne 1) {
    throw "Expected exactly one MSIX signer, found $($signedCms.SignerInfos.Count)."
}

$signerCertificate = $signedCms.SignerInfos[0].Certificate
if ($null -eq $signerCertificate) {
    throw 'The MSIX signature does not include its signer certificate.'
}

$signerThumbprint = Get-NormalizedThumbprint $signerCertificate.Thumbprint
$publicCertificateThumbprint = $null
if (-not [string]::IsNullOrWhiteSpace($CertificatePath)) {
    if (-not (Test-Path -LiteralPath $CertificatePath -PathType Leaf)) {
        throw "Public certificate was not found at '$CertificatePath'."
    }

    $publicCertificate = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new(
        (Resolve-Path -LiteralPath $CertificatePath).ProviderPath)
    try {
        $publicCertificateThumbprint = Get-NormalizedThumbprint $publicCertificate.Thumbprint
        if ($signerThumbprint -ne $publicCertificateThumbprint) {
            throw "MSIX signer thumbprint '$signerThumbprint' does not match public certificate '$publicCertificateThumbprint'."
        }
    }
    finally {
        $publicCertificate.Dispose()
    }
}

# The package SIP recomputes the payload, block map and content-type digests
# the signature covers. WinVerifyTrust reports the result as an HRESULT;
# Get-AuthenticodeSignature folds an untrusted root and an unreadable package
# into the same UnknownError, and signtool prints no code. A sideload
# certificate has no trusted root (CERT_E_UNTRUSTEDROOT 0x800B0109, or
# CERT_E_CHAINING 0x800B010A); its identity is the thumbprint check above.
# Every other result, a digest mismatch (TRUST_E_BAD_DIGEST 0x80096010) or a
# package the SIP cannot read (TRUST_E_SUBJECT_FORM_UNKNOWN 0x800B0003), fails.
if ($null -eq ('StremioMsixVerification.WinTrust' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

namespace StremioMsixVerification
{
    public static class WinTrust
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct FileInfo
        {
            public uint cbStruct;
            public string pcwszFilePath;
            public IntPtr hFile;
            public IntPtr pgKnownSubject;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TrustData
        {
            public uint cbStruct;
            public IntPtr pPolicyCallbackData;
            public IntPtr pSIPClientData;
            public uint dwUIChoice;
            public uint fdwRevocationChecks;
            public uint dwUnionChoice;
            public IntPtr pFile;
            public uint dwStateAction;
            public IntPtr hWVTStateData;
            public IntPtr pwszURLReference;
            public uint dwProvFlags;
            public uint dwUIContext;
            public IntPtr pSignatureSettings;
        }

        private const uint UiNone = 2;
        private const uint ChoiceFile = 1;
        private const uint RevocationCheckNone = 0x10;
        private static readonly Guid GenericVerifyV2 = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

        [DllImport("wintrust.dll", ExactSpelling = true)]
        private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);

        public static int VerifyFile(string path)
        {
            var file = new FileInfo { cbStruct = (uint)Marshal.SizeOf(typeof(FileInfo)), pcwszFilePath = path };
            IntPtr filePointer = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(FileInfo)));
            try
            {
                Marshal.StructureToPtr(file, filePointer, false);
                var data = new TrustData
                {
                    cbStruct = (uint)Marshal.SizeOf(typeof(TrustData)),
                    dwUIChoice = UiNone,
                    dwUnionChoice = ChoiceFile,
                    pFile = filePointer,
                    dwProvFlags = RevocationCheckNone,
                };
                Guid action = GenericVerifyV2;
                return WinVerifyTrust(new IntPtr(-1), ref action, ref data);
            }
            finally
            {
                Marshal.DestroyStructure(filePointer, typeof(FileInfo));
                Marshal.FreeHGlobal(filePointer);
            }
        }
    }
}
'@
}

$trustResult = [StremioMsixVerification.WinTrust]::VerifyFile($resolvedPackagePath)
$trustCode = '0x{0:X8}' -f $trustResult
if ($trustCode -notin @('0x00000000', '0x800B0109', '0x800B010A')) {
    throw "MSIX payload does not match its signature: WinVerifyTrust returned $trustCode."
}

[pscustomobject]@{
    PackagePath                = $resolvedPackagePath
    Sha256                    = $actualSha256
    SignatureHeader           = $header
    SignatureOnlyVerification = 'PASS'
    PayloadVerification       = 'PASS'
    PayloadTrustResult        = $trustCode
    SignerCount               = $signedCms.SignerInfos.Count
    SignerSubject             = $signerCertificate.Subject
    SignerThumbprint          = $signerThumbprint
    CertificateThumbprint     = $publicCertificateThumbprint
}
