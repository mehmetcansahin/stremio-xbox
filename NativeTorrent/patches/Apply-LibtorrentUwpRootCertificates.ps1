param([Parameter(Mandatory)][string]$LibtorrentRoot)
$ErrorActionPreference = 'Stop'
$file = Join-Path (Resolve-Path -LiteralPath $LibtorrentRoot).Path 'src/session_impl.cpp'
# Git checkouts may preserve LF or apply core.autocrlf. Accept only these two
# byte-exact forms of the pinned source, preserving the checkout's line endings.
$validatedPairs = @{
    '82F915CFF948DBF1813F596FCA741687FA699AF699F139DB95FCCFAAFD9A66F6' = '884DE1598A981B988DA4522635AA4DF18C11A72490F05625860345C20F1247FC'
    'C722258AC2EA1568DE31728017A6B346F068F4E27A7A6F49F099913F808205D1' = '91B3E0BF51D25EC4E25BC3238C809215C23B20A808B3DF841B155F67998BC650'
}
$actual = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
if ($validatedPairs.Values -contains $actual) { Write-Output 'Pinned libtorrent UWP root import patch is already applied.'; return }
if (!$validatedPairs.ContainsKey($actual)) { throw 'Unexpected session_impl.cpp hash; this patch requires pinned libtorrent 56ae8ca.' }
$patchedHash = $validatedPairs[$actual]
$text = [IO.File]::ReadAllText($file)
$guard = '#if defined TORRENT_WINDOWS && defined TORRENT_USE_OPENSSL && !defined TORRENT_WINRT'
$replacementGuard = '#if defined TORRENT_WINDOWS && defined TORRENT_USE_OPENSSL'
$before = "`t`t`tHCERTSTORE system_store = CertOpenSystemStoreA(0, `"ROOT`");"
$after = @'
#if defined TORRENT_WINRT
			// UWP supports read-only CertOpenStore, not CertOpenSystemStoreA.
			// Import public roots in memory; keep normal TLS chain/hostname checks.
			HCERTSTORE system_store = CertOpenStore(CERT_STORE_PROV_SYSTEM_W, 0, 0,
				CERT_SYSTEM_STORE_CURRENT_USER | CERT_STORE_READONLY_FLAG
					| CERT_STORE_OPEN_EXISTING_FLAG, L"ROOT");
#else
			HCERTSTORE system_store = CertOpenSystemStoreA(0, "ROOT");
#endif
'@
if (!$text.Contains($guard) -or !$text.Contains($before)) { throw 'Pinned root import block is missing.' }
$newline = if ($text.Contains("`r`n")) { "`r`n" } else { "`n" }
$after = ($after -replace "`r?`n", $newline).TrimEnd("`r", "`n")
$updated = $text.Replace($guard, $replacementGuard).Replace($before, $after)
[IO.File]::WriteAllText($file, $updated, [Text.UTF8Encoding]::new($false))
if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $patchedHash) {
    throw 'Patched libtorrent root-import source hash differs from the validated patch.'
}
Get-FileHash -LiteralPath $file -Algorithm SHA256
