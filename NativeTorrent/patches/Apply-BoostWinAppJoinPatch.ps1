param(
    [Parameter(Mandatory)]
    [string]$BoostRoot
)
$ErrorActionPreference = 'Stop'
$header = Join-Path (Resolve-Path -LiteralPath $BoostRoot).Path 'boost/asio/detail/winapp_thread.hpp'
$originalHash = '48ED68113530F821D08A14B3D00B14400322EBA2C693B3DC0579F4AA0D9E8289'
$patchedHash = '8C5041563EA473860AB26CD2AF21D1ADC5114DCD618F61B312AB6458F8088577'
$text = [IO.File]::ReadAllText($header)
$actualHash = (Get-FileHash -LiteralPath $header -Algorithm SHA256).Hash
if ($actualHash -eq $patchedHash) {
    Write-Output 'Boost winapp_thread join patch is already applied.'
    return
}
if ($actualHash -ne $originalHash) {
    throw 'Unexpected Boost header hash. This patch only applies to the pinned original Boost 1.91.0 archive.'
}
$before = @'
    if (arg_)
      ::WaitForSingleObjectEx(arg_->thread_, INFINITE, false);
'@
$after = @'
    if (arg_)
    {
      // Stremio Xbox probe: complete ownership cleanup after a successful join.
      if (::WaitForSingleObjectEx(arg_->thread_, INFINITE, false) != WAIT_OBJECT_0)
      {
        DWORD last_error = ::GetLastError();
        boost::system::error_code ec(last_error,
            boost::asio::error::get_system_category());
        boost::asio::detail::throw_error(ec, "thread.join");
      }
      ::CloseHandle(arg_->thread_);
      arg_->destroy();
      arg_ = 0;
    }
'@
$newline = if ($text.Contains("`r`n")) { "`r`n" } else { "`n" }
$before = ($before -replace "`r?`n", $newline).TrimEnd("`r", "`n")
$after = ($after -replace "`r?`n", $newline).TrimEnd("`r", "`n")
if (!$text.Contains($before)) { throw 'Expected join implementation was not found.' }
$updated = $text.Replace($before, $after)
[IO.File]::WriteAllText($header, $updated, [Text.UTF8Encoding]::new($false))
if ((Get-FileHash -LiteralPath $header -Algorithm SHA256).Hash -ne $patchedHash) {
    throw 'Patched header hash does not match the validated patch.'
}
Get-FileHash -LiteralPath $header -Algorithm SHA256
