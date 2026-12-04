param([Parameter(Mandatory)][string]$LibtorrentRoot, [switch]$VerifyOnly)
$ErrorActionPreference='Stop'
$root=(Resolve-Path -LiteralPath $LibtorrentRoot).Path
$patch=Get-Content -LiteralPath (Join-Path $PSScriptRoot 'LibtorrentConsumerRecoveryPatch.json') -Raw | ConvertFrom-Json -AsHashtable
$utf8=[Text.UTF8Encoding]::new($false)
function Hash-Bytes([byte[]]$Bytes) { [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Bytes)) }
function File-HashOrNull([string]$Path) { if(Test-Path -LiteralPath $Path){(Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash}else{$null} }
$sessionHash=File-HashOrNull (Join-Path $root 'src/session_impl.cpp')
if($sessionHash -notin $patch.requiredSessionHashes){throw 'Pinned libtorrent UWP ROOT source differs; apply the validated ROOT patch first.'}
$pending=[Collections.Generic.List[object]]::new()
foreach($relative in $patch.files.Keys){
    $rule=$patch.files[$relative]
    $target=[IO.Path]::GetFullPath((Join-Path $root $relative))
    if(!$target.StartsWith($root.TrimEnd('\','/')+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)){throw 'Patch path escaped dependency root.'}
    $actual=File-HashOrNull $target
    if($actual -notin $rule.beforeHashes -and $actual -notin $rule.afterHashes){throw "Unexpected pinned libtorrent source: $relative"}
    if($actual -eq $rule.canonicalAfterSha256){continue}
    if($actual -in $rule.afterHashes){
        $updated=[IO.File]::ReadAllText($target).Replace("`r`n","`n")
    } elseif($rule.ContainsKey('newContent')) {
        $updated=$rule.newContent
    } else {
        $updated=[IO.File]::ReadAllText($target).Replace("`r`n","`n")
        foreach($replacement in $rule.replacements){
            $beforeCount=([regex]::Matches($updated,[regex]::Escape($replacement.before))).Count
            if($beforeCount -eq 1){
                $updated=$updated.Replace($replacement.before,$replacement.after)
            } elseif($beforeCount -ne 0 -or ([regex]::Matches($updated,[regex]::Escape($replacement.after))).Count -ne 1){
                throw "Patch anchor mismatch: $relative"
            }
            # A known earlier patch may already contain this exact replacement.
            # Whole-file input and final canonical hashes still fence every edit.
        }
    }
    $bytes=$utf8.GetBytes($updated.Replace("`r`n","`n").Replace("`n","`r`n"))
    if((Hash-Bytes $bytes) -ne $rule.canonicalAfterSha256){throw "Calculated patch hash differs: $relative"}
    $pending.Add([pscustomobject]@{Target=$target;Bytes=$bytes;Hash=$rule.canonicalAfterSha256})
}
# Validate every input and calculated output before changing any dependency file.
if(!$VerifyOnly){
    foreach($item in $pending){
        $null=New-Item -ItemType Directory -Force -Path (Split-Path -Parent $item.Target)
        [IO.File]::WriteAllBytes($item.Target,$item.Bytes)
        if((File-HashOrNull $item.Target) -ne $item.Hash){throw "Written patch hash differs: $($item.Target)"}
    }
}
[ordered]@{verifiedFiles=$patch.files.Count;wouldChangeFiles=$pending.Count;verifyOnly=[bool]$VerifyOnly} | ConvertTo-Json -Compress
