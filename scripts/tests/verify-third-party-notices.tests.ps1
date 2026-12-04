$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# The package ships third-party code, artwork, a font and translations. This contract keeps the
# shipped license texts the authentic upstream ones, packages each of them at the path
# third_party/third-party-asset-notices.md names, and keeps every packaged asset and DLL accounted for there.
$repositoryRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$notice = Get-Content -LiteralPath (Join-Path $repositoryRoot 'third_party/third-party-asset-notices.md') -Raw -Encoding utf8
$failures = [System.Collections.Generic.List[string]]::new()

# Git checks text out with the platform's line endings; hash the LF form.
function Get-LfSha256([string]$Path) {
    [byte[]]$bytes = [System.IO.File]::ReadAllBytes($Path)
    $normalized = [System.IO.MemoryStream]::new($bytes.Length)
    for ($i = 0; $i -lt $bytes.Length; $i++) {
        if ($bytes[$i] -ne 13 -or $i + 1 -ge $bytes.Length -or $bytes[$i + 1] -ne 10) { $normalized.WriteByte($bytes[$i]) }
    }
    [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($normalized.ToArray()))
}

function Get-RepositoryPath([string]$RelativePath) { [System.IO.Path]::GetFullPath((Join-Path $repositoryRoot $RelativePath)) }

# 1. The shipped license texts, pinned to the reviewed upstream bytes. A dependency upgrade must
#    refresh its text, this table and the notice together.
$licenseTexts = [ordered]@{
    'NativeImageTransport/licenses/curl.txt'                  = '9A0C0F323FA5527BE79263BCF62B33DE111CF30BF67194879B42B988550A9541'
    'NativeImageTransport/licenses/zlib.txt'                  = 'E32FF4E00D9D94930537635291DA39E7E612703334BF6FDE8C7F1686FE8A45A2'
    'NativeTorrent/licenses/Boost-1.0.txt'                    = 'C9BFF75738922193E67FA726FA225535870D2AA1059F91452C411736284AD566'
    'NativeTorrent/licenses/OpenSSL-Apache-2.0.txt'           = '7D5450CB2D142651B8AFA315B5F238EFC805DAD827D91BA367D8516BC9D49E7A'
    'NativeTorrent/licenses/abseil-Apache-2.0.txt'            = 'C79A7FEA0E3CAC04CD43F20E7B648E5A0FF8FA5344E644B0EE09CA1162B62747'
    'NativeTorrent/licenses/libtorrent-BSD.txt'               = '77D319BAF9B855D3F41E7A8A05CE90D407BE1396B16A362BEA2351BFF7E3CE46'
    'NativeTorrent/licenses/nlohmann-MIT.txt'                 = '46A65CFFD1EA955132D95A8DD921640714A8D6B537D2E4E482D31145AE95B603'
    'NativeTorrent/licenses/nlohmann-embedded-notices.txt'    = '64653D9DFFDFB8A378131F19A6BE619B38F551DCDE4E38C682F0BE3FE90C1F9D'
    'NativeTorrent/licenses/try_signal-BSD.txt'               = '18A7C1435A7A7EBC120A181C7309D0D7DFCBEC76BE4950FF23C9AA37F9C93725'
    'third_party/licenses/PlusJakartaSans-OFL.txt'            = '995C7199CAB65954F545996326755DAEE7B63CC6B42B06C13DA1F9502AB08A99'
    'third_party/licenses/dotnet-runtime-LICENSE.txt'         = 'CFC21F5E8BD655AE997EEC916138B707B1D290B83272C02A95C9F821B8C87310'
    'third_party/licenses/dotnet-runtime-THIRD-PARTY-NOTICES.txt' = '66F1D4E44973185519BB4AA8A9718EB22FC7AF2CC532E3AE9CFC4C127EE7FC54'
    'third_party/licenses/stremio-icons-MIT.txt'              = '13DD1B9023C3CA2A3DC34BEBD881E6B3418B0C69E1747D821AAF55C35193F717'
    'third_party/licenses/stremio-translations-MIT.txt'       = '8243C249B09D1AF5646005F86A11FC5C7D828FDBFFD6F35BA08DDC9D22725B8B'
    'third_party/StremioReference/stremio-web/LICENSE.md'     = 'AEF8B4222B79D0DBF6BF17CFFF71C90A6A6BB8917A4162ABE417B469ED22DA2E'
}
foreach ($directory in @('NativeImageTransport/licenses', 'NativeTorrent/licenses', 'third_party/licenses')) {
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $repositoryRoot $directory) -File) {
        if (-not $licenseTexts.Contains("$directory/$($file.Name)")) { $failures.Add("$directory/$($file.Name) is packaged but not reviewed here.") }
    }
}
foreach ($entry in $licenseTexts.GetEnumerator()) {
    $path = Get-RepositoryPath $entry.Key
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { $failures.Add("$($entry.Key) is missing."); continue }
    if ((Get-LfSha256 $path) -ne $entry.Value) { $failures.Add("$($entry.Key) is not the reviewed license text.") }
    if ($notice.IndexOf("``$($entry.Key)``", [System.StringComparison]::Ordinal) -lt 0) { $failures.Add("The notice must name $($entry.Key).") }
}

# 2. Where the dependency trees are restored, the shipped texts are still the ones they install.
foreach ($pair in @(
        @('NativeImageTransport/licenses/curl.txt', 'NativeImageTransport/vcpkg_installed/x64-uwp/share/curl/copyright'),
        @('NativeImageTransport/licenses/zlib.txt', 'NativeImageTransport/vcpkg_installed/x64-uwp/share/zlib/copyright'),
        @('NativeTorrent/licenses/OpenSSL-Apache-2.0.txt', 'NativeImageTransport/vcpkg_installed/x64-uwp/share/openssl/copyright'),
        @('NativeTorrent/licenses/libtorrent-BSD.txt', 'NativeTorrent/.deps/libtorrent/LICENSE'),
        @('NativeTorrent/licenses/try_signal-BSD.txt', 'NativeTorrent/.deps/libtorrent/deps/try_signal/LICENSE'),
        @('NativeTorrent/licenses/Boost-1.0.txt', 'NativeTorrent/.deps/boost_1_91_0/LICENSE_1_0.txt'),
        @('NativeTorrent/licenses/nlohmann-MIT.txt', 'NativeTorrent/third_party/nlohmann/LICENSE.MIT'))) {
    $source = Get-RepositoryPath $pair[1]
    if ((Test-Path -LiteralPath $source -PathType Leaf) -and (Get-LfSha256 $source) -ne (Get-LfSha256 (Get-RepositoryPath $pair[0]))) {
        $failures.Add("$($pair[0]) differs from the restored $($pair[1]); refresh the notice for the new version.")
    }
}
foreach ($port in @(@('curl', 'curl'), @('openssl', 'OpenSSL'), @('zlib', 'zlib'))) {
    $spdx = Get-RepositoryPath "NativeImageTransport/vcpkg_installed/x64-uwp/share/$($port[0])/vcpkg.spdx.json"
    if (-not (Test-Path -LiteralPath $spdx -PathType Leaf)) { continue }
    $version = ((Get-Content -LiteralPath $spdx -Raw | ConvertFrom-Json).packages |
            Where-Object { $_.name -eq $port[0] } | Select-Object -First 1).versionInfo -replace '#.*$', ''
    $row = [regex]::Match($notice, "(?m)^\| \[$($port[1])\]\([^)]*\)[^\r\n]*").Value
    if (-not $row.Contains("| $version |")) { $failures.Add("The notice must list the installed $($port[1]) $version.") }
}

# 3. The project packages every license text at the path the notice's table names, and links the
#    .NET runtime whose notices are shipped.
$evaluation = (& dotnet msbuild (Join-Path $repositoryRoot 'Stremio.csproj') '-nologo' '-p:Configuration=Release' '-p:Platform=x64' `
        '-getItem:Content' '-getProperty:BundledNETCoreAppPackageVersion' 2>&1) -join [Environment]::NewLine
if ($LASTEXITCODE -ne 0) { throw "Stremio.csproj evaluation failed:$([Environment]::NewLine)$evaluation" }
$project = $evaluation | ConvertFrom-Json
$runtimeVersion = $project.Properties.BundledNETCoreAppPackageVersion
if ($notice.IndexOf("``Microsoft.NETCore.App.Runtime.NativeAOT.win-x64`` $runtimeVersion package", [System.StringComparison]::Ordinal) -lt 0) {
    $failures.Add("The notice's .NET runtime texts must come from the linked NativeAOT runtime $runtimeVersion.")
}
$packagedLinks = @{}
foreach ($item in $project.Items.Content) {
    if ($item.PSObject.Properties['Link']) { $packagedLinks[$item.FullPath.ToLowerInvariant()] = $item.Link.Replace('\', '/') }
}
$expectedLinks = [ordered]@{}
foreach ($row in [regex]::Matches($notice, '(?m)^\| `([^`]+)`(?: \([^)]*\))? \| `(Licenses/[^`]+)` \|\s*$')) {
    $source = $row.Groups[1].Value
    $target = $row.Groups[2].Value
    if ($source.EndsWith('/*')) {
        foreach ($file in Get-ChildItem -LiteralPath (Join-Path $repositoryRoot $source.Substring(0, $source.Length - 2)) -File) {
            $expectedLinks[$file.FullName] = $target + $file.Name
        }
    }
    else { $expectedLinks[(Get-RepositoryPath $source)] = $target }
}
foreach ($required in @($licenseTexts.Keys) + 'third_party/third-party-asset-notices.md') {
    if (-not $expectedLinks.Contains((Get-RepositoryPath $required))) { $failures.Add("The notice's package table must map $required.") }
}
foreach ($entry in $expectedLinks.GetEnumerator()) {
    $actual = $packagedLinks[$entry.Key.ToLowerInvariant()]
    if ($actual -ne $entry.Value) {
        $failures.Add("Stremio.csproj must package $([System.IO.Path]::GetRelativePath($repositoryRoot, $entry.Key)) as $($entry.Value) (found: $(if ($actual) { $actual } else { 'not packaged' })).")
    }
}

# 4. Every packaged asset, DLL and the executable is accounted for in the notice.
$tokens = @([regex]::Matches($notice, '`([^`\s]+\.[^`\s]+)`') | ForEach-Object { $_.Groups[1].Value })
foreach ($file in Get-ChildItem -LiteralPath (Join-Path $repositoryRoot 'Assets') -File -Recurse) {
    $relative = [System.IO.Path]::GetRelativePath($repositoryRoot, $file.FullName).Replace('\', '/')
    if (-not ($tokens | Where-Object { $relative -like $_ -or $file.Name -like $_ })) { $failures.Add("The notice must account for $relative.") }
}
$payload = @('Stremio.exe') + @($packagedLinks.Values | Where-Object { $_.EndsWith('.dll', [System.StringComparison]::OrdinalIgnoreCase) } |
        ForEach-Object { [System.IO.Path]::GetFileName($_) })
foreach ($name in $payload | Sort-Object -Unique) {
    if ($tokens -notcontains $name) { $failures.Add("The notice must account for the packaged $name.") }
}

if ($failures.Count -gt 0) { throw ($failures -join [Environment]::NewLine) }
Write-Output 'Third-party notice contract passed.'
