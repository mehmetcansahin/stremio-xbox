#requires -Version 7
<#
.SYNOPSIS
Builds Assets/Fonts/PlusJakartaSans.ttf from the stremio-web reference font
without its Greek character mappings.

.DESCRIPTION
Plus Jakarta Sans has no Greek alphabet, but its maths set maps three Greek
letters: U+0394 (Delta), U+03A9 (Omega) and U+03C0 (pi). In Greek UI text those
three letters were drawn in Plus Jakarta Sans while the rest of the word fell
back to Segoe UI, so pi and Delta stood taller and thinner than their
neighbours (el-GR "Επανάληψη", "Δημοφιλείς").

The copy drops every cmap mapping in Greek and Coptic (U+0370-03FF) and Greek
Extended (U+1F00-1FFF), so a whole Greek word falls back to one font. Only the
cmap table and head.checkSumAdjustment change. Every other table (glyf, gvar,
fvar, HVAR, GSUB, GPOS, name, ...) is copied byte for byte, and the glyphs
stay in the font: U+2206 (increment) and U+2126 (ohm) still map to theirs.

The source hash is pinned, so the output is reproducible; the contract
scripts/tests/verify-app-font-greek-coverage.tests.ps1 regenerates it and
compares.
#>
[CmdletBinding()]
param(
    [string]$SourcePath,
    [string]$OutputPath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repositoryRoot = Split-Path -Parent $PSScriptRoot
if (-not $SourcePath) {
    $SourcePath = Join-Path $repositoryRoot 'third_party/StremioReference/stremio-web/assets/fonts/PlusJakartaSans.ttf'
}
if (-not $OutputPath) {
    $OutputPath = Join-Path $repositoryRoot 'Assets/Fonts/PlusJakartaSans.ttf'
}

# stremio-web assets/fonts/PlusJakartaSans.ttf, Plus Jakarta Sans 2.006 (variable, wght 200-800).
$expectedSourceSha256 = 'CA8CEFD42D9D711CC864703355CB935DC9829E45D7C31F0AB5791CB8F77637C8'
$greekRanges = @(@(0x0370, 0x03FF), @(0x1F00, 0x1FFF))

function Read-U16([byte[]]$Data, [int]$Offset) { ([int]$Data[$Offset] -shl 8) -bor $Data[$Offset + 1] }
function Read-U32([byte[]]$Data, [int]$Offset) {
    ([uint32]$Data[$Offset] -shl 24) -bor ([uint32]$Data[$Offset + 1] -shl 16) -bor ([uint32]$Data[$Offset + 2] -shl 8) -bor [uint32]$Data[$Offset + 3]
}
function Write-U16([byte[]]$Data, [int]$Offset, [int]$Value) {
    $v = $Value -band 0xFFFF
    $Data[$Offset] = [byte]($v -shr 8); $Data[$Offset + 1] = [byte]($v -band 0xFF)
}
function Write-U32([byte[]]$Data, [int]$Offset, [uint32]$Value) {
    $Data[$Offset] = [byte](($Value -shr 24) -band 0xFF); $Data[$Offset + 1] = [byte](($Value -shr 16) -band 0xFF)
    $Data[$Offset + 2] = [byte](($Value -shr 8) -band 0xFF); $Data[$Offset + 3] = [byte]($Value -band 0xFF)
}
# OpenType table checksum: the sum of big-endian uint32 words, zero-padded, modulo 2^32.
function Get-TableChecksum([byte[]]$Data) {
    [uint64]$sum = 0
    for ($i = 0; $i -lt $Data.Length; $i += 4) {
        [uint64]$word = 0
        for ($k = 0; $k -lt 4; $k++) {
            $word = $word * 256 + $(if ($i + $k -lt $Data.Length) { $Data[$i + $k] } else { 0 })
        }
        $sum = ($sum + $word) % 4294967296
    }
    [uint32]$sum
}
function Test-Greek([int]$Start, [int]$End) {
    foreach ($range in $greekRanges) {
        if ($Start -le $range[1] -and $End -ge $range[0]) {
            if ($Start -lt $range[0] -or $End -gt $range[1]) {
                throw ('cmap segment U+{0:X4}-U+{1:X4} straddles a Greek range; this script only drops whole segments.' -f $Start, $End)
            }
            return $true
        }
    }
    $false
}

# Rebuilds a format 4 subtable without its Greek segments. idRangeOffset is relative to its own slot,
# so every kept segment that indexes glyphIdArray is re-aimed at the same glyphIdArray entry.
function Remove-GreekSegments([byte[]]$Data, [int]$Base) {
    $length = Read-U16 $Data ($Base + 2)
    $language = Read-U16 $Data ($Base + 4)
    $segCount = [int]((Read-U16 $Data ($Base + 6)) / 2)
    $endsAt = $Base + 14
    $startsAt = $endsAt + 2 * $segCount + 2
    $deltasAt = $startsAt + 2 * $segCount
    $rangesAt = $deltasAt + 2 * $segCount
    $glyphsAt = $rangesAt + 2 * $segCount
    [byte[]]$glyphIdArray = if ($glyphsAt -lt $Base + $length) { $Data[$glyphsAt..($Base + $length - 1)] } else { @() }

    $kept = [System.Collections.Generic.List[object]]::new()
    $removed = [System.Collections.Generic.List[string]]::new()
    for ($i = 0; $i -lt $segCount; $i++) {
        $start = Read-U16 $Data ($startsAt + 2 * $i)
        $end = Read-U16 $Data ($endsAt + 2 * $i)
        if (Test-Greek $start $end) {
            $removed.Add($(if ($start -eq $end) { 'U+{0:X4}' -f $start } else { 'U+{0:X4}-U+{1:X4}' -f $start, $end }))
            continue
        }
        $rangeOffset = Read-U16 $Data ($rangesAt + 2 * $i)
        # Byte offset into glyphIdArray that this segment's first code point reads, or -1.
        $glyphOffset = if ($rangeOffset -eq 0) { -1 } else { $rangeOffset - 2 * ($segCount - $i) }
        $kept.Add([pscustomobject]@{ Start = $start; End = $end; Delta = Read-U16 $Data ($deltasAt + 2 * $i); GlyphOffset = $glyphOffset })
    }

    $newCount = $kept.Count
    $newLength = 16 + 8 * $newCount + $glyphIdArray.Length
    if ($newLength -gt 0xFFFF) { throw 'format 4 subtable too long.' }
    $entrySelector = [int][Math]::Floor([Math]::Log($newCount, 2))
    $searchRange = 2 * [int][Math]::Pow(2, $entrySelector)
    $out = [byte[]]::new($newLength)
    Write-U16 $out 0 4
    Write-U16 $out 2 $newLength
    Write-U16 $out 4 $language
    Write-U16 $out 6 (2 * $newCount)
    Write-U16 $out 8 $searchRange
    Write-U16 $out 10 $entrySelector
    Write-U16 $out 12 (2 * $newCount - $searchRange)
    $ends = 14; $starts = $ends + 2 * $newCount + 2; $deltas = $starts + 2 * $newCount; $ranges = $deltas + 2 * $newCount
    for ($i = 0; $i -lt $newCount; $i++) {
        $segment = $kept[$i]
        Write-U16 $out ($ends + 2 * $i) $segment.End
        Write-U16 $out ($starts + 2 * $i) $segment.Start
        Write-U16 $out ($deltas + 2 * $i) $segment.Delta
        Write-U16 $out ($ranges + 2 * $i) $(if ($segment.GlyphOffset -lt 0) { 0 } else { 2 * ($newCount - $i) + $segment.GlyphOffset })
    }
    [Array]::Copy($glyphIdArray, 0, $out, $ranges + 2 * $newCount, $glyphIdArray.Length)
    [pscustomobject]@{ Bytes = $out; Removed = $removed }
}

$source = [System.IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $SourcePath))
$sourceHash = [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($source))
if ($sourceHash -ne $expectedSourceSha256) {
    throw "Unexpected source font $SourcePath (SHA-256 $sourceHash, expected $expectedSourceSha256)."
}
if ((Read-U32 $source 0) -ne 0x00010000) { throw 'Not a TrueType font.' }

$numTables = Read-U16 $source 4
$tables = for ($i = 0; $i -lt $numTables; $i++) {
    $record = 12 + 16 * $i
    $offset = [int](Read-U32 $source ($record + 8))
    $length = [int](Read-U32 $source ($record + 12))
    [pscustomobject]@{
        Tag = [System.Text.Encoding]::ASCII.GetString($source, $record, 4)
        Checksum = Read-U32 $source ($record + 4)
        Offset = $offset
        Data = [byte[]]$source[$offset..($offset + $length - 1)]
    }
}

# cmap: rebuild each distinct subtable once; encoding records that share a subtable keep sharing it.
$cmapTable = $tables | Where-Object Tag -EQ 'cmap'
$cmap = [byte[]]$cmapTable.Data
$encodingCount = Read-U16 $cmap 2
$subtableOffsets = for ($i = 0; $i -lt $encodingCount; $i++) { [int](Read-U32 $cmap (4 + 8 * $i + 4)) }
$distinct = $subtableOffsets | Sort-Object -Unique
$newOffsets = @{}
$subtables = [System.Collections.Generic.List[byte[]]]::new()
$position = 4 + 8 * $encodingCount
$removedCodePoints = $null
foreach ($offset in $distinct) {
    $format = Read-U16 $cmap $offset
    if ($format -ne 4) { throw "cmap subtable format $format is not supported by this script." }
    $rebuilt = Remove-GreekSegments $cmap $offset
    $removedCodePoints = $rebuilt.Removed
    $newOffsets[$offset] = $position
    $subtables.Add($rebuilt.Bytes)
    $position += $rebuilt.Bytes.Length
}
$newCmap = [byte[]]::new($position)
[Array]::Copy($cmap, 0, $newCmap, 0, 4 + 8 * $encodingCount)
for ($i = 0; $i -lt $encodingCount; $i++) { Write-U32 $newCmap (4 + 8 * $i + 4) ([uint32]$newOffsets[$subtableOffsets[$i]]) }
$position = 4 + 8 * $encodingCount
foreach ($subtable in $subtables) { [Array]::Copy($subtable, 0, $newCmap, $position, $subtable.Length); $position += $subtable.Length }
$cmapTable.Data = $newCmap

# Table data keeps its physical order; only offsets after cmap move.
$head = $tables | Where-Object Tag -EQ 'head'
Write-U32 $head.Data 8 0
$cursor = 12 + 16 * $numTables
foreach ($table in ($tables | Sort-Object Offset)) {
    $table | Add-Member -NotePropertyName NewOffset -NotePropertyValue $cursor
    $cursor += ($table.Data.Length + 3) -band -bnot 3
}
$font = [byte[]]::new($cursor)
[Array]::Copy($source, 0, $font, 0, 12)
for ($i = 0; $i -lt $numTables; $i++) {
    $table = $tables[$i]
    $checksum = Get-TableChecksum $table.Data
    if ($table.Tag -ne 'cmap' -and $checksum -ne $table.Checksum) {
        throw "Checksum of the unchanged $($table.Tag) table does not match its record."
    }
    $record = 12 + 16 * $i
    [Array]::Copy($source, $record, $font, $record, 4)
    Write-U32 $font ($record + 4) $checksum
    Write-U32 $font ($record + 8) ([uint32]$table.NewOffset)
    Write-U32 $font ($record + 12) ([uint32]$table.Data.Length)
    [Array]::Copy($table.Data, 0, $font, $table.NewOffset, $table.Data.Length)
}
# head.checkSumAdjustment = 0xB1B0AFBA minus the whole-font checksum, modulo 2^32.
$adjustment = [uint32](([uint64]2981146554 + 4294967296 - [uint64](Get-TableChecksum $font)) % 4294967296)
Write-U32 $font ($head.NewOffset + 8) $adjustment

New-Item -ItemType Directory -Force -Path (Split-Path -Parent $OutputPath) | Out-Null
[System.IO.File]::WriteAllBytes($OutputPath, $font)
Write-Output "Removed cmap mappings: $($removedCodePoints -join ', ')"
Write-Output "Source  SHA-256 $sourceHash"
Write-Output ('Output  SHA-256 {0} ({1})' -f [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($font)), $OutputPath)
