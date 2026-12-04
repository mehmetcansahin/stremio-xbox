[CmdletBinding()]
param(
    [string]$AssetsPath,
    [string]$PackagePath,
    [string]$NativeDllPath,
    [string]$ReportPath
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (-not $AssetsPath -and -not $PackagePath) { throw 'Supply AssetsPath and/or PackagePath.' }
$report = [ordered]@{ engine='libtorrent'; checkedUtc=[DateTime]::UtcNow.ToString('O') }
if ($AssetsPath) {
    $assets = Get-Content -LiteralPath $AssetsPath -Raw | ConvertFrom-Json
    $forbidden = @($assets.libraries.PSObject.Properties.Name | Where-Object { $_ -match '^(MonoTorrent(?:\.[^/]*)?|ReusableTasks)/' })
    if ($forbidden.Count) { throw "Forbidden restored torrent dependencies: $($forbidden -join ', ')" }
    $report.assetsPath = (Resolve-Path -LiteralPath $AssetsPath).Path
    $report.restoredDependencyCount = @($assets.libraries.PSObject.Properties).Count
}
if ($PackagePath) {
    if (-not $NativeDllPath) { throw 'NativeDllPath is required to bind a package to the tested production DLL.' }
    $zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $PackagePath).Path)
    try {
        $forbidden = @($zip.Entries | Where-Object { $_.Name -match '(?i)(MonoTorrent|ReusableTasks|LibtorrentProbe\.Native)' })
        if ($forbidden.Count) { throw 'Package contains a legacy or prototype torrent engine.' }
        $entries = @($zip.Entries | Where-Object { $_.FullName -eq 'Stremio.NativeTorrent.dll' })
        if ($entries.Count -ne 1) { throw 'Package must contain exactly one production torrent DLL at its root.' }
        $stream = $entries[0].Open()
        try { $packageNativeHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
        finally { $stream.Dispose() }
        $expected = (Get-FileHash -LiteralPath $NativeDllPath -Algorithm SHA256).Hash
        if ($packageNativeHash -ne $expected) { throw 'Packaged native engine differs from the tested DLL.' }
        foreach ($dependency in @('libssl-3-x64.dll','libcrypto-3-x64.dll')) {
            if ($null -eq $zip.GetEntry($dependency)) { throw "Required native dependency absent: $dependency" }
        }
        $report.packagePath = (Resolve-Path -LiteralPath $PackagePath).Path
        $report.packageSha256 = (Get-FileHash -LiteralPath $PackagePath -Algorithm SHA256).Hash
        $report.nativeSha256 = $packageNativeHash
        $report.entries = @($zip.Entries.FullName)
    } finally { $zip.Dispose() }
}
$report.result = 'PASS'
$json = $report | ConvertTo-Json -Depth 5
if ($ReportPath) { [IO.File]::WriteAllText([IO.Path]::GetFullPath($ReportPath),$json) }
$json
