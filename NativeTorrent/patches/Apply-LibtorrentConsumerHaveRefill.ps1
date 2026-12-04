param([Parameter(Mandatory)][string]$LibtorrentRoot, [switch]$VerifyOnly)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $LibtorrentRoot).Path
$recipe = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'LibtorrentConsumerHaveRefillPatch.json') -Raw | ConvertFrom-Json -AsHashtable
if ($recipe.schema -ne 'stremio.libtorrent.consumer-have-refill.patch-recipe.v1') { throw 'Unexpected consumer HAVE refill recipe schema.' }
$utf8 = [Text.UTF8Encoding]::new($false, $true)
function Hash-Bytes([byte[]]$Bytes) { [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Bytes)) }
function Target-Path([string]$Relative) {
    if ([IO.Path]::IsPathRooted($Relative)) { throw 'Patch path must be relative.' }
    $target = [IO.Path]::GetFullPath((Join-Path $root $Relative))
    if (!$target.StartsWith($root.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw 'Patch path escaped dependency root.' }
    return $target
}
$expectedFiles = @('include/libtorrent/aux_/torrent.hpp', 'src/peer_connection.cpp', 'src/torrent.cpp')
if ((($recipe.files.Keys | Sort-Object) -join '|') -cne (($expectedFiles | Sort-Object) -join '|')) { throw 'Recipe must contain exactly the three reviewed files.' }
$pending = [Collections.Generic.List[object]]::new()
$alreadyApplied = 0
$beforeFiles = 0
$inputPins = [Collections.Generic.List[object]]::new()
foreach ($guard in $recipe.requiredInputs) {
    $target = Target-Path $guard.path
    $bytes = [IO.File]::ReadAllBytes($target)
    $hash = Hash-Bytes $bytes
    if ($hash -notin $guard.sha256 -or $bytes.LongLength -notin $guard.bytes) { throw "Required ConsumerRecovery/ROOT input differs: $($guard.path)" }
    $inputPins.Add([pscustomobject]@{Target=$target;Hash=$hash;Bytes=$bytes.LongLength})
}
foreach ($relative in $expectedFiles) {
    $rule = $recipe.files[$relative]
    $target = Target-Path $relative
    $sourceBytes = [IO.File]::ReadAllBytes($target)
    $actual = Hash-Bytes $sourceBytes
    $inputPins.Add([pscustomobject]@{Target=$target;Hash=$actual;Bytes=$sourceBytes.LongLength})
    $knownAfter = @($rule.variants | Where-Object { $_.canonicalAfterSha256 -ceq $actual -and $_.canonicalAfterBytes -eq $sourceBytes.LongLength })
    if ($knownAfter.Count -gt 0) { ++$alreadyApplied; continue }
    $knownBefore = @($rule.variants | Where-Object { $_.beforeSha256 -ceq $actual -and $_.beforeBytes -eq $sourceBytes.LongLength })
    if ($knownBefore.Count -ne 1) { throw "Unexpected pinned consumer HAVE refill source: $relative" }
    ++$beforeFiles
    $expected = $knownBefore[0]
    $replacements = @($rule.replacements)
    if ($expected.ContainsKey('replacementIndexes')) {
        $replacements = @($replacements | Where-Object { $_.index -in $expected.replacementIndexes })
    }
    $updated = $utf8.GetString($sourceBytes).Replace("`r`n", "`n")
    foreach ($replacement in $replacements) {
        $count = ([regex]::Matches($updated, [regex]::Escape($replacement.before))).Count
        if ($count -ne 1) { throw "Unique reviewed hunk anchor differs: $relative hunk $($replacement.index)" }
        $updated = $updated.Replace($replacement.before, $replacement.after)
    }
    $bytes = $utf8.GetBytes($updated.Replace("`r`n", "`n").Replace("`n", "`r`n"))
    if ((Hash-Bytes $bytes) -cne $expected.canonicalAfterSha256 -or $bytes.LongLength -ne $expected.canonicalAfterBytes) { throw "Calculated consumer HAVE refill output differs: $relative" }
    $pending.Add([pscustomobject]@{Target=$target;Bytes=$bytes;Hash=$expected.canonicalAfterSha256})
}
# Recheck every guard and target after all hunk calculations, before the first
# dependency write. Unknown or partially modified files are never fuzzy-patched.
foreach ($pin in $inputPins) {
    $bytes = [IO.File]::ReadAllBytes($pin.Target)
    if ((Hash-Bytes $bytes) -cne $pin.Hash -or $bytes.LongLength -ne $pin.Bytes) { throw "Patch input changed during validation: $($pin.Target)" }
}
if (!$VerifyOnly) {
    foreach ($item in $pending) {
        [IO.File]::WriteAllBytes($item.Target, $item.Bytes)
        if ((Get-FileHash -LiteralPath $item.Target -Algorithm SHA256).Hash -cne $item.Hash) { throw "Written consumer HAVE refill output differs: $($item.Target)" }
    }
}
[ordered]@{verifiedFiles=$expectedFiles.Count;verifiedRequiredInputs=$recipe.requiredInputs.Count;inputBeforeFiles=$beforeFiles;alreadyAppliedFiles=$alreadyApplied;wouldChangeFiles=$pending.Count;verifyOnly=[bool]$VerifyOnly} | ConvertTo-Json -Compress
