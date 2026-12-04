param(
    [Parameter(Mandatory)][string]$LibtorrentRoot,
    [ValidateSet(1,4)][int]$Budget = 1,
    [switch]$VerifyOnly
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $LibtorrentRoot).Path
$path = Join-Path $root 'include/libtorrent/aux_/active_consumer_queue.hpp'
# Both profiles include bounded first-request bootstrap. Recognize the exact
# pre-bootstrap headers only as cutover inputs; never emit the old predicate.
$pins = @{
    1 = '398957A694B2084B27F6054ABFBAC75AB965C57A56C62750E760BAB982245FB0'
    4 = '624F3FA9212B860604E0F8630A63F09A1BFB0F404DB0416A533B11A2FDD04EFB'
}
$legacyPins = @{
    1 = '40E39FBFD72A53148728C9658B33AFD0C5FC56FC3476E73E4AFBDF4A3EBAD340'
    4 = 'F4CEF7C1DE6F7C267871D073F086A6A3AE3D629EFE00A32DF94794E1FBABE809'
}
if (!(Test-Path -LiteralPath $path -PathType Leaf)) {
    if ($Budget -ne 1 -or (Test-Path -LiteralPath $path)) { throw 'The reviewed recovery header is required.' }
    [ordered]@{budget=1;stage='before-recovery-patch';wouldChangeFiles=0;changedFiles=0} | ConvertTo-Json -Compress
    return
}
$bytes = [IO.File]::ReadAllBytes($path)
$hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
$current = @($pins.Keys | Where-Object { $pins[$_] -ceq $hash })
$legacy = @($legacyPins.Keys | Where-Object { $legacyPins[$_] -ceq $hash })
$text = [Text.Encoding]::UTF8.GetString($bytes)
if ($bytes.Length -eq 2044 -and $current.Count -eq 1) {
    $inputBudget = $current[0]
} elseif ($bytes.Length -eq 2013 -and $legacy.Count -eq 1) {
    $inputBudget = $legacy[0]
    $text = $text.Replace('if (!counts.valid() || counts.requested == 0) return 0;',
        'if (!counts.valid() || (counts.requested == 0 && counts.free_blocks() == 0)) return 0;')
} else { throw 'Unrecognized recovery header; no experiment patch applied.' }
$replacement = [Text.UTF8Encoding]::new($false).GetBytes(
    $text.Replace(('int orphan_budget = ' + $inputBudget + ';'), ('int orphan_budget = ' + $Budget + ';')))
if ($replacement.Length -ne 2044 -or [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($replacement)) -cne $pins[$Budget]) {
    throw 'Budget/bootstrap substitution differs from the reviewed candidate.'
}
$wouldChange = [int]($hash -cne $pins[$Budget])
if ($wouldChange) {
    if (!$VerifyOnly) {
        if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([IO.File]::ReadAllBytes($path))) -cne $hash) {
            throw 'Recovery header changed during experiment preparation.'
        }
        [IO.File]::WriteAllBytes($path, $replacement)
    }
}
[ordered]@{budget=$Budget;inputBudget=$inputBudget;bootstrapEnabled=$true;inputSha256=$hash;targetSha256=$pins[$Budget];wouldChangeFiles=$wouldChange;changedFiles=$(if($VerifyOnly){0}else{$wouldChange});verifyOnly=[bool]$VerifyOnly} | ConvertTo-Json -Compress
