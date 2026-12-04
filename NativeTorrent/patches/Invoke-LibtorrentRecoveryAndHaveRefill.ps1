param(
    [Parameter(Mandatory)][string]$LibtorrentRoot,
    [string]$ConsumerRecoveryHelperPath = (Join-Path $PSScriptRoot 'Apply-LibtorrentConsumerRecovery.ps1'),
    [string]$HaveRefillHelperPath = (Join-Path $PSScriptRoot 'Apply-LibtorrentConsumerHaveRefill.ps1'),
    [switch]$VerifyOnly
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $LibtorrentRoot).Path
function Hash-Bytes([byte[]]$Bytes) { [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Bytes)) }
function Read-Pin([string]$Path) {
    if (!(Test-Path -LiteralPath $Path -PathType Leaf)) {
        if (Test-Path -LiteralPath $Path) { throw "Expected file, found another path type: $Path" }
        return [pscustomobject]@{path=$Path;bytes=$null;sha256=$null}
    }
    $bytes = [IO.File]::ReadAllBytes($Path)
    return [pscustomobject]@{path=$Path;bytes=$bytes.LongLength;sha256=(Hash-Bytes $bytes)}
}
function Target-Path([string]$Relative) {
    if ([IO.Path]::IsPathRooted($Relative)) { throw 'Patch path must be relative.' }
    $path = [IO.Path]::GetFullPath((Join-Path $root $Relative))
    if (!$path.StartsWith($root.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw 'Patch path escaped dependency root.' }
    return $path
}
function Recheck-Pins($Pins) {
    foreach ($pin in $Pins) {
        $current = Read-Pin $pin.path
        if ($current.sha256 -cne $pin.sha256 -or $current.bytes -ne $pin.bytes) { throw "Input changed after recognition: $($pin.path)" }
    }
}
function Invoke-VerifiedHelper([string]$Path, [bool]$DryRun) {
    $output = @(& $Path -LibtorrentRoot $root -VerifyOnly:$DryRun)
    if ($output.Count -ne 1 -or $output[0] -isnot [string]) { throw 'Patch helper returned an unexpected report.' }
    return $output[0] | ConvertFrom-Json -AsHashtable
}
$ConsumerRecoveryHelperPath = (Resolve-Path -LiteralPath $ConsumerRecoveryHelperPath).Path
$HaveRefillHelperPath = (Resolve-Path -LiteralPath $HaveRefillHelperPath).Path
$legacyRecipePath = Join-Path (Split-Path -Parent $ConsumerRecoveryHelperPath) 'LibtorrentConsumerRecoveryPatch.json'
$haveRecipePath = Join-Path (Split-Path -Parent $HaveRefillHelperPath) 'LibtorrentConsumerHaveRefillPatch.json'
# These exact helpers/recipes include the bounded first-request cutover.
# Unknown assets never authorize fallback to the whole-file recovery recipe.
$assets = @(
    @{path=$ConsumerRecoveryHelperPath;bytes=3125;sha256='1425E4C9BFB70A89BC417CB9CBE815E475FA7FDE7ADCDA5DD734A739E92B40B4'},
    @{path=$legacyRecipePath;bytes=741452;sha256='F9E1839C30304A3691747344DB602EE98C59A6C6D9943F28FBFB8ADEC5408A14'},
    @{path=$HaveRefillHelperPath;bytes=4521;sha256='8C9C82572EB0C2174A12BDDE6D8100CE4A73ACBA997768D238E386A7F3C0FE50'},
    @{path=$haveRecipePath;bytes=28178;sha256='2269052B06E6348C51E95EC64EDFC9259A9E0FC6EC00DE3D6378088D5ED50300'}
)
Recheck-Pins $assets
$legacy = Get-Content -LiteralPath $legacyRecipePath -Raw | ConvertFrom-Json -AsHashtable
$have = Get-Content -LiteralPath $haveRecipePath -Raw | ConvertFrom-Json -AsHashtable
if ($have.schema -cne 'stremio.libtorrent.consumer-have-refill.patch-recipe.v1') { throw 'Unexpected HAVE refill recipe schema.' }
$targets = @('include/libtorrent/aux_/torrent.hpp', 'src/peer_connection.cpp', 'src/torrent.cpp')
$required = @(
    'include/libtorrent/aux_/active_consumer_queue.hpp',
    'include/libtorrent/aux_/consumer_recovery.hpp',
    'include/libtorrent/aux_/peer_connection.hpp',
    'include/libtorrent/consumer_recovery_observation.hpp',
    'include/libtorrent/extensions.hpp',
    'include/libtorrent/torrent_handle.hpp',
    'src/session_impl.cpp',
    'src/torrent_handle.cpp'
)
if ((($have.files.Keys | Sort-Object) -join '|') -cne (($targets | Sort-Object) -join '|')) { throw 'Unexpected HAVE refill targets.' }
if ((($have.requiredInputs.path | Sort-Object) -join '|') -cne (($required | Sort-Object) -join '|')) { throw 'Unexpected HAVE refill required inputs.' }
if ((($legacy.files.Keys | Sort-Object) -join '|') -cne (((@($targets) + @($required | Where-Object { $_ -cne 'src/session_impl.cpp' })) | Sort-Object) -join '|')) { throw 'Unexpected legacy mutation scope.' }
$pins = [Collections.Generic.List[object]]::new()
$sourcePins = @{}
foreach ($relative in (@($targets) + @($required))) {
    $pin = Read-Pin (Target-Path $relative)
    $pins.Add($pin)
    $sourcePins[$relative] = $pin
}
foreach ($pin in $assets) { $pins.Add([pscustomobject]$pin) }
# Classify all three targets before invoking either helper. A target that is
# neither an exact new before/after nor an exact legacy state is terminal. A
# partial new state must have all three in the new recipe and all eight guards;
# it never falls through to the whole-file legacy torrent replacement.
$states = [ordered]@{}
$afterCount = 0
foreach ($relative in $targets) {
    $pin = $sourcePins[$relative]
    $rule = $have.files[$relative]
    $after = @($rule.variants | Where-Object { $_.canonicalAfterSha256 -ceq $pin.sha256 -and $_.canonicalAfterBytes -eq $pin.bytes })
    $before = @($rule.variants | Where-Object { $_.beforeSha256 -ceq $pin.sha256 -and $_.beforeBytes -eq $pin.bytes })
    if ($after.Count -gt 0) { $states[$relative]='have-after'; ++$afterCount }
    elseif ($before.Count -gt 0) { $states[$relative]='have-before' }
    elseif ($pin.sha256 -cin $legacy.files[$relative].beforeHashes -or $pin.sha256 -cin $legacy.files[$relative].afterHashes) { $states[$relative]='legacy-known' }
    else { throw "Unrecognized source state, no patch applied: $relative" }
}
$legacyWouldChange = 0
if ($afterCount -gt 0) {
    if (@($states.Values | Where-Object { $_ -ceq 'legacy-known' }).Count -gt 0) { throw 'A partial HAVE refill state cannot contain an upstream legacy target.' }
    $haveProbe = Invoke-VerifiedHelper $HaveRefillHelperPath $true
    if ($haveProbe.verifiedFiles -ne 3 -or $haveProbe.verifiedRequiredInputs -ne 8 -or $haveProbe.alreadyAppliedFiles -ne $afterCount -or $haveProbe.inputBeforeFiles -ne (3-$afterCount)) { throw 'Unexpected HAVE refill recognition counts.' }
    $stage = if ($afterCount -eq 3) { 'have-refill-applied' } else { 'have-refill-partial' }
    $haveWouldChange = [int]$haveProbe.wouldChangeFiles
    Recheck-Pins $pins
    if (!$VerifyOnly) { $applied = Invoke-VerifiedHelper $HaveRefillHelperPath $false }
} else {
    # The unchanged legacy verifier checks all ten possible inputs and all of
    # its calculated canonical outputs. Project those exact output hashes into
    # every new before-state and guard, including the unchanged ROOT source.
    # Thus no catch/failure path authorizes legacy mutation on an unknown file.
    $legacyProbe = Invoke-VerifiedHelper $ConsumerRecoveryHelperPath $true
    if ($legacyProbe.verifiedFiles -ne 10) { throw 'Unexpected legacy recognition count.' }
    foreach ($relative in $targets) {
        $projectedHash = $legacy.files[$relative].canonicalAfterSha256
        if (@($have.files[$relative].variants | Where-Object { $_.beforeSha256 -ceq $projectedHash }).Count -ne 1) { throw "Legacy output is not a reviewed new input: $relative" }
    }
    foreach ($guard in $have.requiredInputs) {
        if ($legacy.files.ContainsKey($guard.path)) {
            if ($legacy.files[$guard.path].canonicalAfterSha256 -cnotin $guard.sha256) { throw "Legacy output differs from a new required input: $($guard.path)" }
        } else {
            $pin = $sourcePins[$guard.path]
            if ($pin.sha256 -cnotin $guard.sha256 -or $pin.bytes -notin $guard.bytes) { throw "Unchanged ROOT input differs: $($guard.path)" }
        }
    }
    # When every legacy input is already canonical, validate new hunk anchors
    # and outputs now as well. An initial or interrupted legacy checkout uses the
    # legacy verifier's canonical output pins and receives this same hunk
    # validation immediately after the separately verified legacy apply.
    if ($legacyProbe.wouldChangeFiles -eq 0) {
        $haveProbe = Invoke-VerifiedHelper $HaveRefillHelperPath $true
        if ($haveProbe.verifiedFiles -ne 3 -or $haveProbe.verifiedRequiredInputs -ne 8 -or $haveProbe.inputBeforeFiles -ne 3 -or $haveProbe.alreadyAppliedFiles -ne 0) { throw 'Unexpected new before-state recognition counts.' }
    }
    $stage = 'legacy-to-have-refill'
    $legacyWouldChange = [int]$legacyProbe.wouldChangeFiles
    $haveWouldChange = 3
    Recheck-Pins $pins
    if (!$VerifyOnly) {
        $legacyApplied = Invoke-VerifiedHelper $ConsumerRecoveryHelperPath $false
        Recheck-Pins $assets
        $haveProbe = Invoke-VerifiedHelper $HaveRefillHelperPath $true
        if ($haveProbe.verifiedFiles -ne 3 -or $haveProbe.verifiedRequiredInputs -ne 8 -or $haveProbe.inputBeforeFiles -ne 3 -or $haveProbe.alreadyAppliedFiles -ne 0) { throw 'Unexpected projected legacy output state.' }
        $applied = Invoke-VerifiedHelper $HaveRefillHelperPath $false
    }
}
if (!$VerifyOnly) {
    $final = Invoke-VerifiedHelper $HaveRefillHelperPath $true
    if ($final.verifiedFiles -ne 3 -or $final.verifiedRequiredInputs -ne 8 -or $final.alreadyAppliedFiles -ne 3 -or $final.wouldChangeFiles -ne 0) { throw 'Final HAVE refill verification differs.' }
}
[ordered]@{stage=$stage;verifiedTargetFiles=3;verifiedRequiredInputs=8;targetStates=$states;legacySkipped=($afterCount -gt 0);legacyWouldChangeFiles=$legacyWouldChange;haveWouldChangeFiles=$haveWouldChange;verifyOnly=[bool]$VerifyOnly} | ConvertTo-Json -Compress
