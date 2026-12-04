[CmdletBinding()]
param(
    [string] $ProjectPath,

    [string] $MsBuildPath,

    [string] $OutputDirectory,

    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release',

    [ValidateSet('Production', 'QA')]
    [string] $Channel = 'Production',

    [ValidateSet(
        'Control',
        'InboundV1',
        'Ipv6V1',
        'UploadGuard512V1',
        'UploadGuard1024V1',
        'BufferV1',
        'Connections120V1')]
    [string] $TorrentExperiment = 'Control',

    # Sideload: an unsigned SideloadOnly .msix with the checked-in identity of
    # the channel, for Dev Mode. Store: an unsigned .msixupload that carries the
    # Partner Center identity read from -StoreIdentityPath.
    [ValidateSet('Sideload', 'Store')]
    [string] $Distribution = 'Sideload',

    [string] $StoreIdentityPath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

if ($Channel -ne 'QA' -and $TorrentExperiment -ne 'Control') {
    throw 'Non-Control torrent experiments can only be built with -Channel QA.'
}

if ($Distribution -eq 'Store') {
    if ($Channel -ne 'Production' -or $Configuration -ne 'Release') {
        throw 'Store packages are built only with -Channel Production -Configuration Release.'
    }
    if ([string]::IsNullOrWhiteSpace($StoreIdentityPath)) {
        throw 'A Store package needs -StoreIdentityPath: the Package.StoreAssociation.xml Visual Studio wrote when you associated the app, or a JSON file with the Partner Center Product identity values and ReservedNames.'
    }
}
elseif (-not [string]::IsNullOrWhiteSpace($StoreIdentityPath)) {
    throw '-StoreIdentityPath applies only to -Distribution Store.'
}

function Resolve-MsBuildPath {
    param(
        [string] $RequestedPath
    )

    if (-not [string]::IsNullOrWhiteSpace($RequestedPath)) {
        if (-not (Test-Path -LiteralPath $RequestedPath -PathType Leaf)) {
            throw "MSBuild was not found at '$RequestedPath'."
        }

        return (Resolve-Path -LiteralPath $RequestedPath).ProviderPath
    }

    $programFilesX86 = [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFilesX86)
    $vsWherePath = Join-Path $programFilesX86 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path -LiteralPath $vsWherePath -PathType Leaf) {
        $locatedPaths = @(& $vsWherePath -latest -products * -requires Microsoft.Component.MSBuild -find 'MSBuild\Current\Bin\MSBuild.exe')
        $locatedPath = $locatedPaths | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
        if ($locatedPath) {
            return (Resolve-Path -LiteralPath $locatedPath).ProviderPath
        }
    }

    throw 'Visual Studio MSBuild was not found. Install the Visual Studio MSBuild component or pass -MsBuildPath.'
}

# One argument for a Windows command line, as CommandLineToArgvW reads it back:
# backslashes before a quote and at the end of a quoted argument are doubled,
# so "C:\spaced dir\" does not swallow its closing quote.
function ConvertTo-WindowsCommandLineArgument([string] $Argument) {
    if ($Argument -ne '' -and $Argument -notmatch '[\s"]') { return $Argument }
    return '"' + (($Argument -replace '(\\*)"', '$1$1\"') -replace '(\\+)$', '$1$1') + '"'
}

function Invoke-MsBuild {
    param(
        [string] $ExecutablePath,
        [string[]] $Arguments
    )

    $startInfo = [System.Diagnostics.ProcessStartInfo]::new()
    $startInfo.FileName = $ExecutablePath
    $startInfo.UseShellExecute = $false
    $startInfo.Environment.Clear()
    $seenNames = [System.Collections.Generic.HashSet[string]]::new(
        [System.StringComparer]::OrdinalIgnoreCase)
    foreach ($entry in [System.Environment]::GetEnvironmentVariables().GetEnumerator()) {
        if ($entry.Key -ieq 'Path') {
            continue
        }
        if ($seenNames.Add([string] $entry.Key)) {
            $startInfo.Environment[[string] $entry.Key] = [string] $entry.Value
        }
    }
    $startInfo.Environment['Path'] = $env:Path
    if ($null -ne $startInfo.PSObject.Properties['ArgumentList']) {
        foreach ($argument in $Arguments) {
            $startInfo.ArgumentList.Add($argument)
        }
    }
    else {
        # Windows PowerShell 5.1 targets the .NET Framework ProcessStartInfo,
        # which has no ArgumentList property. Keep the direct powershell.exe
        # invocation supported by quoting the same argument vector there.
        $startInfo.Arguments = ($Arguments | ForEach-Object { ConvertTo-WindowsCommandLineArgument $_ }) -join ' '
    }

    $process = [System.Diagnostics.Process]::Start($startInfo)
    $process.WaitForExit()
    return $process.ExitCode
}

function Read-PackageManifest([string] $Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "Package manifest was not found at '$Path'."
    }

    $document = New-Object System.Xml.XmlDocument
    $document.PreserveWhitespace = $true
    $document.Load((Resolve-Path -LiteralPath $Path).ProviderPath)
    return $document
}

# Local names keep the lookups independent of the manifest namespace prefixes.
function ConvertTo-LocalNameXPath([string] $Path) {
    return (@($Path.Split('/')) | ForEach-Object { "*[local-name()='$_']" }) -join '/'
}

function Select-XmlChild([System.Xml.XmlNode] $Node, [string] $Path) {
    return $Node.SelectSingleNode((ConvertTo-LocalNameXPath $Path))
}

function Get-XmlChildText([System.Xml.XmlNode] $Node, [string] $Path) {
    $child = Select-XmlChild $Node $Path
    if ($null -eq $child) {
        return ''
    }
    return $child.InnerText.Trim()
}

# Every value of one attribute across the matching elements, sorted and joined.
function Get-XmlAttributeList([System.Xml.XmlNode] $Node, [string] $Path, [string] $Attribute) {
    return (@($Node.SelectNodes((ConvertTo-LocalNameXPath $Path)) |
            ForEach-Object { $_.GetAttribute($Attribute) } |
            Sort-Object) -join ', ')
}

function Get-ManifestFacts([System.Xml.XmlDocument] $Manifest) {
    $identity = Select-XmlChild $Manifest 'Package/Identity'
    if ($null -eq $identity) {
        throw 'The package manifest has no Package/Identity.'
    }
    return [pscustomobject]@{
        Name                   = $identity.GetAttribute('Name')
        Publisher              = $identity.GetAttribute('Publisher')
        Version                = $identity.GetAttribute('Version')
        PublisherDisplayName   = Get-XmlChildText $Manifest 'Package/Properties/PublisherDisplayName'
        DisplayName            = Get-XmlChildText $Manifest 'Package/Properties/DisplayName'
        ApplicationDisplayName = Get-XmlAttributeList $Manifest 'Package/Applications/Application/VisualElements' 'DisplayName'
        Protocols              = Get-XmlAttributeList $Manifest 'Package/Applications/Application/Extensions/Extension/Protocol' 'Name'
        DeviceFamilies         = Get-XmlAttributeList $Manifest 'Package/Dependencies/TargetDeviceFamily' 'Name'
    }
}

# Name_PublisherId, where the publisher ID is the first 64 bits of the SHA-256
# of the UTF-16LE publisher, padded to 65 bits and written as 13 base32 digits.
function Get-PackageFamilyName([string] $Name, [string] $Publisher) {
    $sha256 = [System.Security.Cryptography.SHA256]::Create()
    try {
        $hash = $sha256.ComputeHash([System.Text.Encoding]::Unicode.GetBytes($Publisher))
    }
    finally {
        $sha256.Dispose()
    }
    $bits = (-join ($hash[0..7] | ForEach-Object { [Convert]::ToString($_, 2).PadLeft(8, '0') })) + '0'
    $alphabet = '0123456789abcdefghjkmnpqrstvwxyz'
    $publisherId = -join (0..12 | ForEach-Object { $alphabet[[Convert]::ToInt32($bits.Substring($_ * 5, 5), 2)] })
    return "${Name}_$publisherId"
}

# The Partner Center values come only from the publisher's own file: the
# Package.StoreAssociation.xml Visual Studio writes when it associates the app,
# or JSON keyed by the labels of Partner Center > Product identity plus the
# ReservedNames of the product. Without the reserved names nothing shows that
# the identity belongs to this app, so they are required.
function Read-StoreIdentity([string] $Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "Store identity file was not found at '$Path'."
    }

    $resolvedPath = (Resolve-Path -LiteralPath $Path).ProviderPath
    $labels = [ordered]@{
        Name                 = 'Package/Identity/Name'
        Publisher            = 'Package/Identity/Publisher'
        PublisherDisplayName = 'Package/Properties/PublisherDisplayName'
    }
    $values = @{}
    $reservedNames = @()
    $packageFamilyName = ''
    switch ([System.IO.Path]::GetExtension($resolvedPath).ToLowerInvariant()) {
        '.json' {
            $json = Get-Content -LiteralPath $resolvedPath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($json -isnot [System.Management.Automation.PSCustomObject]) {
                throw "'$resolvedPath' must hold one JSON object with the Partner Center Product identity values."
            }
            foreach ($key in $labels.Keys) {
                $property = $json.PSObject.Properties[$labels[$key]]
                $values[$key] = if ($null -eq $property) { '' } else { ([string] $property.Value).Trim() }
            }
            $reserved = $json.PSObject.Properties['ReservedNames']
            if ($null -ne $reserved) {
                $reservedNames = @($reserved.Value | ForEach-Object { ([string] $_).Trim() } | Where-Object { $_ })
            }
            $familyProperty = $json.PSObject.Properties['Package Family Name (PFN)']
            if ($null -ne $familyProperty) {
                $packageFamilyName = ([string] $familyProperty.Value).Trim()
            }
        }
        '.xml' {
            $association = New-Object System.Xml.XmlDocument
            $association.Load($resolvedPath)
            $root = $association.DocumentElement
            if ($null -eq $root -or $root.LocalName -ne 'StoreAssociation') {
                throw "'$resolvedPath' is not a Package.StoreAssociation.xml file."
            }
            $values.Name = Get-XmlChildText $root 'ProductReservedInfo/MainPackageIdentityName'
            $values.Publisher = Get-XmlChildText $root 'Publisher'
            $values.PublisherDisplayName = Get-XmlChildText $root 'PublisherDisplayName'
            $reservedNames = @(
                $root.SelectNodes((ConvertTo-LocalNameXPath 'ProductReservedInfo/ReservedNames/ReservedName')) |
                    ForEach-Object { $_.InnerText.Trim() } |
                    Where-Object { $_ })
        }
        default {
            throw "'$resolvedPath' must be a Package.StoreAssociation.xml or a .json Partner Center identity file."
        }
    }

    $missing = @($labels.Keys | Where-Object { [string]::IsNullOrWhiteSpace($values[$_]) } | ForEach-Object { $labels[$_] })
    if ($missing.Count -gt 0) {
        throw "'$resolvedPath' does not give $($missing -join ', '). Copy them from Partner Center > your app > Product identity."
    }
    if ($reservedNames.Count -eq 0) {
        throw "'$resolvedPath' does not list the ReservedNames of the product. Copy them from Partner Center > your app > Product management > Manage app names."
    }
    # The Store assigns the values. A valid manifest name need not contain
    # a dot, and a publisher can be a full X.500 name rather than a GUID.
    if ($values.Name -notmatch '^[A-Za-z0-9.-]{3,50}$') {
        throw "Package/Identity/Name '$($values.Name)' is not a Partner Center package identity name."
    }
    try {
        $null = [System.Security.Cryptography.X509Certificates.X500DistinguishedName]::new($values.Publisher)
    } catch {
        throw "Package/Identity/Publisher is not a valid distinguished name."
    }
    if ($values.Publisher -notmatch '^CN=.+' -or $values.Publisher -eq 'CN=00000000-0000-0000-0000-000000000000') {
        throw "Package/Identity/Publisher '$($values.Publisher)' is not a Partner Center publisher ID."
    }
    if ($values.PublisherDisplayName -match '[<>]' -or $values.PublisherDisplayName.Length -gt 256) {
        throw "Package/Properties/PublisherDisplayName '$($values.PublisherDisplayName)' is not a Partner Center publisher display name."
    }

    return [pscustomobject]@{
        Name                 = $values.Name
        Publisher            = $values.Publisher
        PublisherDisplayName = $values.PublisherDisplayName
        ReservedNames        = $reservedNames
        PackageFamilyName    = $packageFamilyName
    }
}

# Checks the package MSBuild wrote, not the inputs: the identity, display
# names, protocols and device families of the selected manifest, the VCLibs
# framework the native DLLs import, the executable, the native DLLs with their
# curl/OpenSSL/zlib imports, and QA fixtures only where Debug QA ships them.
function Assert-MsixPayload {
    param(
        [System.IO.Compression.ZipArchive] $Archive,
        [string] $Label,
        [pscustomobject] $Expected,
        [string[]] $RequiredPayload,
        [string] $FrameworkDependency,
        [bool] $AllowQaFixtures
    )

    $manifestEntry = $Archive.GetEntry('AppxManifest.xml')
    if ($null -eq $manifestEntry) {
        throw "$Label has no AppxManifest.xml."
    }
    $reader = New-Object System.IO.StreamReader($manifestEntry.Open())
    try {
        $packaged = New-Object System.Xml.XmlDocument
        $packaged.Load($reader)
    }
    finally {
        $reader.Dispose()
    }

    $actual = Get-ManifestFacts $packaged
    foreach ($property in 'Name', 'Publisher', 'Version', 'PublisherDisplayName', 'DisplayName', 'ApplicationDisplayName', 'Protocols', 'DeviceFamilies') {
        if ($actual.$property -cne $Expected.$property) {
            throw "$Label has $property '$($actual.$property)' instead of '$($Expected.$property)'."
        }
    }
    $architecture = (Select-XmlChild $packaged 'Package/Identity').GetAttribute('ProcessorArchitecture')
    if ($architecture -ne 'x64') {
        throw "$Label is built for '$architecture' instead of x64."
    }
    $framework = $packaged.SelectSingleNode(
        "/*[local-name()='Package']/*[local-name()='Dependencies']/*[local-name()='PackageDependency' and @Name='$FrameworkDependency']")
    if ($null -eq $framework) {
        throw "$Label does not declare its $FrameworkDependency framework dependency."
    }

    $entries = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($entry in $Archive.Entries) {
        [void] $entries.Add([System.Uri]::UnescapeDataString($entry.FullName))
    }
    $executable = (Select-XmlChild $packaged 'Package/Applications/Application').GetAttribute('Executable')
    $missing = @(@($executable) + $RequiredPayload | Where-Object { -not $entries.Contains($_) })
    if ($missing.Count -gt 0) {
        throw "$Label is missing payload: $($missing -join ', ')."
    }
    if (-not $AllowQaFixtures) {
        $fixtures = @($entries | Where-Object { $_ -like 'QA/*' } | Sort-Object)
        if ($fixtures.Count -gt 0) {
            throw "$Label carries QA fixtures only Debug QA packages may ship: $($fixtures -join ', ')."
        }
    }
}

if ([string]::IsNullOrWhiteSpace($ProjectPath)) {
    $ProjectPath = Join-Path $PSScriptRoot '..\Stremio.csproj'
}

if (-not (Test-Path -LiteralPath $ProjectPath -PathType Leaf)) {
    throw "Project was not found at '$ProjectPath'."
}

$resolvedProjectPath = (Resolve-Path -LiteralPath $ProjectPath).ProviderPath
$projectDirectory = Split-Path -Parent $resolvedProjectPath
$productionManifestPath = Join-Path $projectDirectory 'Package.appxmanifest'
$qaManifestPath = Join-Path $projectDirectory 'scripts\qa\Package.appxmanifest'
$production = Get-ManifestFacts (Read-PackageManifest $productionManifestPath)
$qa = Get-ManifestFacts (Read-PackageManifest $qaManifestPath)

# QA installs beside Production on the same console: it needs its own package
# identity and must not take over the Production protocol.
if ($qa.Name -eq $production.Name) {
    throw "The QA manifest reuses the Production identity name '$($qa.Name)'; QA needs its own identity to install beside Production."
}
$productionProtocols = @($production.Protocols -split ', ' | Where-Object { $_ })
$sharedProtocols = @($qa.Protocols -split ', ' | Where-Object { $_ -and $productionProtocols -contains $_ })
if ($sharedProtocols.Count -gt 0) {
    throw "The QA manifest declares the Production protocol $($sharedProtocols -join ', '); each channel needs its own protocol."
}

$expected = if ($Channel -eq 'QA') { $qa } else { $production }

if ($Distribution -eq 'Store') {
    $storeIdentity = Read-StoreIdentity $StoreIdentityPath
    if ($storeIdentity.Name -eq $qa.Name) {
        throw "Package/Identity/Name '$($storeIdentity.Name)' is the QA identity; QA packages are never submitted to the Store."
    }
    # The Partner Center name may equal the Production sideload name. The
    # publisher is what separates the two packages, so it may never be a
    # local sideload publisher.
    if (@($production.Publisher, $qa.Publisher) -contains $storeIdentity.Publisher) {
        throw "Package/Identity/Publisher '$($storeIdentity.Publisher)' is the local sideload publisher, not a Partner Center publisher ID."
    }
    $storeFamilyName = Get-PackageFamilyName $storeIdentity.Name $storeIdentity.Publisher
    if ($storeIdentity.PackageFamilyName -and $storeIdentity.PackageFamilyName -ne $storeFamilyName) {
        throw "Package Family Name (PFN) '$($storeIdentity.PackageFamilyName)' does not match Package/Identity/Name and Package/Identity/Publisher, which give '$storeFamilyName'."
    }
    if ($storeIdentity.ReservedNames -cnotcontains $production.DisplayName) {
        throw "The display name '$($production.DisplayName)' is not reserved for this product; Partner Center reserved: $($storeIdentity.ReservedNames -join ', ')."
    }
    if ($production.DeviceFamilies -ne 'Windows.Xbox') {
        throw "A Store package must target only Windows.Xbox; Package.appxmanifest targets '$($production.DeviceFamilies)'."
    }
    # Store versions keep the fourth part at 0 and must rise with every submission.
    if ($production.Version -notmatch '^\d+\.\d+\.\d+\.0$') {
        throw "Store packages need a version whose fourth part is 0; Package.appxmanifest has $($production.Version)."
    }
}

$resolvedMsBuildPath = Resolve-MsBuildPath -RequestedPath $MsBuildPath
$repositoryRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).ProviderPath

if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $buildId = '{0}-{1}' -f [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss'), [guid]::NewGuid().ToString('N').Substring(0, 8)
    $outputPrefix = if ($Distribution -eq 'Store') { 'XboxStore' } else { 'XboxRelease' }
    $OutputDirectory = Join-Path $repositoryRoot (Join-Path 'AppPackages' ("$outputPrefix-$buildId"))
}

$resolvedOutputDirectory = [System.IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Path $resolvedOutputDirectory -Force | Out-Null

# The checked-in manifest keeps its sideload identity; the Store build reads a
# generated copy that differs only in the Partner Center identity.
$storeManifestPath = $null
if ($Distribution -eq 'Store') {
    $storeManifest = Read-PackageManifest $productionManifestPath
    $storeManifestIdentity = Select-XmlChild $storeManifest 'Package/Identity'
    $storeManifestIdentity.SetAttribute('Name', $storeIdentity.Name)
    $storeManifestIdentity.SetAttribute('Publisher', $storeIdentity.Publisher)
    (Select-XmlChild $storeManifest 'Package/Properties/PublisherDisplayName').InnerText = $storeIdentity.PublisherDisplayName
    $storeManifestPath = Join-Path $resolvedOutputDirectory 'Package.Store.appxmanifest'
    $storeManifest.Save($storeManifestPath)
    $expected = Get-ManifestFacts $storeManifest
}

$packageExtension = if ($Distribution -eq 'Store') { '.msixupload' } else { '.msix' }
function Get-OutputPackages {
    @(Get-ChildItem -LiteralPath $resolvedOutputDirectory -Filter "*$packageExtension" -File -Recurse -ErrorAction SilentlyContinue |
        Where-Object { $_.Extension -eq $packageExtension })
}

$existingPackages = @{}
Get-OutputPackages | ForEach-Object {
    $existingPackages[$_.FullName] = @{
        LastWriteTimeUtc = $_.LastWriteTimeUtc
        Length = $_.Length
    }
}

$packageDirectoryArgument = $resolvedOutputDirectory.TrimEnd([char[]]@('\', '/')) + [System.IO.Path]::DirectorySeparatorChar
$msbuildArguments = @(
    $resolvedProjectPath,
    '/restore',
    '/t:Build',
    "/p:Configuration=$Configuration",
    "/p:StremioBuildChannel=$Channel",
    "/p:StremioTorrentExperiment=$TorrentExperiment",
    '/p:Platform=x64',
    '/p:RuntimeIdentifier=win-x64',
    '/p:GenerateAppxPackageOnBuild=true',
    '/p:AppxPackageSigningEnabled=false',
    "/p:UapAppxPackageBuildMode=$(if ($Distribution -eq 'Store') { 'StoreOnly' } else { 'SideloadOnly' })",
    '/p:AppxBundle=Never',
    "/p:AppxPackageDir=$packageDirectoryArgument"
)
if ($null -ne $storeManifestPath) {
    $msbuildArguments += "/p:StremioStoreAppxManifest=$storeManifestPath"
}
$msbuildArguments += '/m'

Write-Host "Building unsigned Xbox $Distribution package with '$resolvedMsBuildPath'."
Write-Host "Identity: $($expected.Name), $($expected.Publisher), $($expected.Version) for $($expected.DeviceFamilies)"
Write-Host "Package output: $resolvedOutputDirectory"

$msbuildExitCode = Invoke-MsBuild -ExecutablePath $resolvedMsBuildPath -Arguments $msbuildArguments
if ($msbuildExitCode -ne 0) {
    throw "MSBuild failed with exit code $msbuildExitCode."
}

$freshPackages = @(
    Get-OutputPackages |
        Where-Object {
            $previous = $existingPackages[$_.FullName]
            $null -eq $previous -or
                $_.LastWriteTimeUtc -ne $previous.LastWriteTimeUtc -or
                $_.Length -ne $previous.Length
        } |
        Sort-Object FullName
)

if ($freshPackages.Count -eq 0) {
    throw "MSBuild completed without producing a fresh $packageExtension in '$resolvedOutputDirectory'."
}

$requiredPayload = @('Stremio.NativeTorrent.dll', 'Stremio.NativeImage.dll', 'libssl-3-x64.dll', 'libcrypto-3-x64.dll', 'Assets/Icons/trailer.png')
if ($Configuration -eq 'Debug') {
    $requiredPayload += @('libcurl-d.dll', 'zd.dll')
    $frameworkDependency = 'Microsoft.VCLibs.140.00.Debug'
    $frameworkPackage = 'Microsoft.VCLibs.x64.Debug.14.00.appx'
}
else {
    $requiredPayload += @('libcurl.dll', 'z.dll')
    $frameworkDependency = 'Microsoft.VCLibs.140.00'
    $frameworkPackage = 'Microsoft.VCLibs.x64.14.00.appx'
}
# Stremio.csproj packages these for Debug QA only; the development playback
# fixture opens them through ms-appx:///QA/.
$allowQaFixtures = $Channel -eq 'QA' -and $Configuration -eq 'Debug'
if ($allowQaFixtures) {
    $requiredPayload += @('QA/multitrack.mp4', 'QA/mkv-smoke.mkv', 'QA/subtitles.srt')
}
$packageFamilyName = Get-PackageFamilyName $expected.Name $expected.Publisher

$results = foreach ($package in $freshPackages) {
    $dependencies = @()
    if ($Distribution -eq 'Store') {
        $upload = [System.IO.Compression.ZipFile]::OpenRead($package.FullName)
        try {
            $inner = @($upload.Entries | Where-Object { $_.FullName -like '*.msix' })
            if ($inner.Count -ne 1) {
                throw "'$($package.FullName)' must hold exactly one .msix; it holds $($inner.Count)."
            }
            $extracted = Join-Path ([System.IO.Path]::GetTempPath()) ('xbox-store-{0}.msix' -f [guid]::NewGuid().ToString('N'))
            try {
                [System.IO.Compression.ZipFileExtensions]::ExtractToFile($inner[0], $extracted)
                $archive = [System.IO.Compression.ZipFile]::OpenRead($extracted)
                try {
                    Assert-MsixPayload $archive "$($package.Name) ($($inner[0].FullName))" $expected $requiredPayload $frameworkDependency $allowQaFixtures
                }
                finally {
                    $archive.Dispose()
                }
            }
            finally {
                Remove-Item -LiteralPath $extracted -Force -ErrorAction SilentlyContinue
            }
        }
        finally {
            $upload.Dispose()
        }
    }
    else {
        $archive = [System.IO.Compression.ZipFile]::OpenRead($package.FullName)
        try {
            Assert-MsixPayload $archive $package.Name $expected $requiredPayload $frameworkDependency $allowQaFixtures
        }
        finally {
            $archive.Dispose()
        }
        # Dev Mode does not fetch frameworks: install this one with the app if the console lacks it.
        $frameworkPath = Join-Path $package.DirectoryName (Join-Path 'Dependencies\x64' $frameworkPackage)
        if (-not (Test-Path -LiteralPath $frameworkPath -PathType Leaf)) {
            throw "'$($package.FullName)' has no $frameworkPackage in its Dependencies\x64 folder."
        }
        $dependencies = @($frameworkPath)
    }

    # Callers keep the FileInfo of the package (FullName is its path); the
    # verified facts ride along as note properties.
    $package | Add-Member -PassThru -NotePropertyMembers ([ordered]@{
        Distribution         = $Distribution
        Channel              = $Channel
        Configuration        = $Configuration
        Dependencies         = $dependencies
        IdentityName         = $expected.Name
        Publisher            = $expected.Publisher
        PublisherDisplayName = $expected.PublisherDisplayName
        Version              = $expected.Version
        PackageFamilyName    = $packageFamilyName
        DisplayName          = $expected.DisplayName
        Protocols            = $expected.Protocols
        DeviceFamilies       = $expected.DeviceFamilies
        StoreManifestPath    = $storeManifestPath
    })
}

Write-Host "Verified unsigned Xbox $Distribution package(s) for $packageFamilyName ($($expected.DisplayName)):"
foreach ($result in $results) {
    Write-Host "  $($result.FullName)"
    foreach ($dependency in $result.Dependencies) {
        Write-Host "    framework: $dependency"
    }
}
if ($Distribution -eq 'Store') {
    Write-Host 'Upload the .msixupload in Partner Center. This script neither signs nor submits it.'
}
else {
    Write-Host "Sign the .msix with a certificate whose subject is '$($expected.Publisher)' before installing it."
}

$results
