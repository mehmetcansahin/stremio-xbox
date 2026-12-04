param(
    [ValidateSet('Prepare','Configure','Build','All')][string]$Phase='All',
    [ValidateSet('Release','Debug')][string]$Configuration='Release',
    [switch]$HostTests,
    [string]$BuildDirectory,
    [ValidateSet(1,4)][int]$ConsumerOrphanBudget=1,
    [switch]$ExtendedConsumerTrace,
    [string]$CMakePath='C:/Program Files/Microsoft Visual Studio/18/Community/Common7/IDE/CommonExtensions/Microsoft/CMake/CMake/bin/cmake.exe'
)
$ErrorActionPreference='Stop'
$repoRoot=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$nativeRoot=Join-Path $repoRoot 'NativeTorrent'
$deps=Join-Path $nativeRoot '.deps'
$build=if($BuildDirectory){[IO.Path]::GetFullPath($BuildDirectory)}else{Join-Path $nativeRoot $(if($HostTests){'.build/host'}else{'.build/uwp'})}
$source=Join-Path $deps 'libtorrent'
$boost=Join-Path $deps 'boost_1_91_0'
$openssl=Join-Path $repoRoot 'NativeImageTransport/vcpkg_installed/x64-uwp'
$output=Join-Path $nativeRoot $(if($HostTests){"bin/host/$Configuration"}else{"bin/x64/$Configuration"})
$pinnedCommit='56ae8caba38bf154ffc210403cb23f91d0ecaa49'
$trySignalCommit='105cce59972f925a33aa6b1c3109e4cd3caf583d'
New-Item -ItemType Directory -Force -Path $deps,$build,$output | Out-Null
function Invoke-CMake([string[]]$Arguments,[string]$Label) {
    $info=[Diagnostics.ProcessStartInfo]::new($CMakePath)
    $info.UseShellExecute=$false; $info.CreateNoWindow=$true
    $info.RedirectStandardOutput=$true; $info.RedirectStandardError=$true
    foreach($argument in $Arguments){$info.ArgumentList.Add($argument)}
    $environmentMap=[Collections.Generic.Dictionary[string,string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach($entry in [Environment]::GetEnvironmentVariables('Process').GetEnumerator()){$environmentMap[[string]$entry.Key]=[string]$entry.Value}
    $info.Environment.Clear()
    foreach($entry in $environmentMap.GetEnumerator()){$info.Environment[$entry.Key]=$entry.Value}
    $process=[Diagnostics.Process]::new();$process.StartInfo=$info;[void]$process.Start()
    $stdout=$process.StandardOutput.ReadToEndAsync();$stderr=$process.StandardError.ReadToEndAsync()
    $process.WaitForExit()
    $log=Join-Path $build "$Label.log"
    [IO.File]::WriteAllText($log,$stdout.Result+[Environment]::NewLine+$stderr.Result)
    Get-Content -LiteralPath $log -Tail 45
    if($process.ExitCode -ne 0){throw "$Label failed ($($process.ExitCode)): $log"}
}
function Get-SourceSnapshot {
    $files=@(Get-ChildItem (Join-Path $nativeRoot 'src'),(Join-Path $nativeRoot 'include'),(Join-Path $nativeRoot 'patches') -File -Recurse)
    # Include every dependency translation unit/header: local scheduler patches
    # must be bound to the binary just as the native adapter and ROOT patch are.
    $files+=Get-ChildItem (Join-Path $source 'src'),(Join-Path $source 'include') -File -Recurse
    $files+=Get-ChildItem (Join-Path $source 'deps/try_signal') -File -Recurse | Where-Object { $_.FullName -notmatch '[\\/]\.git[\\/]' }
    $files+=Get-Item (Join-Path $nativeRoot 'CMakeLists.txt'),(Join-Path $nativeRoot 'third_party/nlohmann/json.hpp'),(Join-Path $source 'CMakeLists.txt'),$PSCommandPath
    $snapshot=[ordered]@{}
    foreach($file in ($files | Sort-Object FullName)){
        $name=[IO.Path]::GetRelativePath($repoRoot,$file.FullName).Replace('\','/')
        $snapshot[$name]=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
    }
    return $snapshot
}
if($Phase -in @('Prepare','All')) {
    if(!(Test-Path -LiteralPath (Join-Path $source 'CMakeLists.txt'))) {
        $localSource=Join-Path $repoRoot 'artifacts/research/torrent-engine-choice-2026-09-19/libtorrent/source-v2.1.1'
        $origin=if(Test-Path -LiteralPath $localSource){$localSource}else{'https://github.com/arvidn/libtorrent.git'}
        & git clone --no-hardlinks $origin $source
        if($LASTEXITCODE -ne 0){throw 'libtorrent clone failed'}
        & git -C $source checkout --detach $pinnedCommit
        if($LASTEXITCODE -ne 0){throw 'libtorrent checkout failed'}
    }
    $actual=(& git -c "safe.directory=$($source.Replace('\','/'))" -C $source rev-parse HEAD).Trim()
    if($actual -ne $pinnedCommit){throw "Unexpected libtorrent revision $actual"}
    $signal=Join-Path $source 'deps/try_signal'
    if(!(Test-Path -LiteralPath (Join-Path $signal 'CMakeLists.txt'))) {
        $localSignal=Join-Path $repoRoot 'artifacts/research/libtorrent-xbox-probe-2026-09-22/native/libtorrent-src/deps/try_signal'
        $signalOrigin=if(Test-Path -LiteralPath (Join-Path $localSignal 'CMakeLists.txt')){$localSignal}else{'https://github.com/arvidn/try_signal.git'}
        & git clone --no-hardlinks $signalOrigin $signal
        if($LASTEXITCODE -ne 0){throw 'try_signal clone failed'}
        & git -C $signal checkout --detach $trySignalCommit
        if($LASTEXITCODE -ne 0){throw 'try_signal checkout failed'}
    }
    # Revalidated on every run, like libtorrent: a checkout moved or edited
    # after the clone must not reach the binary.
    $signalSafe="safe.directory=$($signal.Replace('\','/'))"
    $signalActual=(& git -c $signalSafe -C $signal rev-parse HEAD).Trim()
    if($signalActual -ne $trySignalCommit){throw "Unexpected try_signal revision $signalActual"}
    if(& git -c $signalSafe -C $signal status --porcelain){throw 'try_signal sources are modified'}
    if(!(Test-Path -LiteralPath (Join-Path $boost 'boost/version.hpp'))) {
        $archive=Join-Path $deps 'boost_1_91_0.7z'
        if(!(Test-Path -LiteralPath $archive)) {
            $localArchive=Join-Path $repoRoot 'artifacts/research/libtorrent-xbox-probe-2026-09-22/native/boost_1_91_0.7z'
            if(Test-Path -LiteralPath $localArchive){Copy-Item -LiteralPath $localArchive -Destination $archive}
            else{Invoke-WebRequest 'https://archives.boost.io/release/1.91.0/source/boost_1_91_0.7z' -OutFile $archive}
        }
        if((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne '9446C37FD86FECD95254EBE5D368A66EF9B09CEC4592B2746979076657E24E65'){throw 'Boost archive hash mismatch'}
        # Use the bundled CMake/libarchive: Windows tar can reject unrelated
        # Unicode filenames while traversing this 7z even with a member filter.
        $unpack = New-Item -ItemType Directory -Path (Join-Path $deps ("boost-unpack-" + [guid]::NewGuid().ToString('N')))
        try {
            & $CMakePath -E chdir $unpack.FullName $CMakePath -E tar xf $archive -- 'boost_1_91_0/boost' 'boost_1_91_0/LICENSE_1_0.txt'
            if($LASTEXITCODE -ne 0){throw 'Boost extraction failed'}
            [IO.Directory]::Move((Join-Path $unpack.FullName 'boost_1_91_0'), $boost)
        } finally {
            Remove-Item -LiteralPath $unpack.FullName -Recurse -Force
        }
    }
    & (Join-Path $nativeRoot 'patches/Apply-BoostWinAppJoinPatch.ps1') -BoostRoot $boost
    if(!(Test-Path -LiteralPath (Join-Path $openssl 'lib/libcrypto.lib'))){throw 'Build the existing NativeImageTransport x64-uwp OpenSSL dependency first.'}
}
$budgetHelper=Join-Path $nativeRoot 'patches/Apply-LibtorrentOrphanBudgetExperiment.ps1'
$restoreBudget=$false
try {
if(Test-Path -LiteralPath (Join-Path $source 'src/session_impl.cpp')) {
    & $budgetHelper -LibtorrentRoot $source -Budget 1
    & (Join-Path $nativeRoot 'patches/Apply-LibtorrentUwpRootCertificates.ps1') -LibtorrentRoot $source
    & (Join-Path $nativeRoot 'patches/Invoke-LibtorrentRecoveryAndHaveRefill.ps1') -LibtorrentRoot $source
    $restoreBudget=$true
    & $budgetHelper -LibtorrentRoot $source -Budget $ConsumerOrphanBudget
}
if($Phase -in @('Configure','All')) {
    $arguments=@('-S',$nativeRoot,'-B',$build,'-G','Visual Studio 18 2026','-A','x64',
        "-DLIBTORRENT_SOURCE_DIR=$source","-DBOOST_ROOT=$boost",'-DBoost_NO_BOOST_CMAKE=ON','-DBoost_NO_SYSTEM_PATHS=ON',
        '-DCMAKE_POLICY_DEFAULT_CMP0167=OLD',"-DOPENSSL_ROOT_DIR=$openssl",'-DOPENSSL_USE_STATIC_LIBS=OFF','-DCMAKE_CXX_FLAGS_INIT=/MP4')
    if($HostTests){$arguments+='-DNT_HOST_TESTS=ON'}
    else{$arguments+=@('-DCMAKE_SYSTEM_NAME=WindowsStore','-DCMAKE_SYSTEM_VERSION=10.0.26100.0','-DCMAKE_VS_WINDOWS_TARGET_PLATFORM_MIN_VERSION=10.0.19041.0')}
    $arguments+="-DNT_EXTENDED_CONSUMER_TRACE=$(if($ExtendedConsumerTrace){'ON'}else{'OFF'})"
    Invoke-CMake $arguments 'configure'
}
if($Phase -in @('Build','All')) {
    # Bind the manifest to the configured trace capacity; -Phase Build never relabels a stale cache.
    $cacheFile=Join-Path $build 'CMakeCache.txt'
    $traceEntry=if(Test-Path -LiteralPath $cacheFile){Select-String -LiteralPath $cacheFile -Pattern '^NT_SCHEDULER_TRACE_CAPACITY:INTERNAL=(64|2)$' | Select-Object -First 1}
    if(!$traceEntry){throw "$build has no configured scheduler trace capacity; run -Phase Configure first."}
    $traceCapacity=[int]$traceEntry.Matches[0].Groups[1].Value
    $requestedTraceCapacity=if($HostTests -or $ExtendedConsumerTrace){64}else{2}
    if($traceCapacity -ne $requestedTraceCapacity){throw "$build is configured for scheduler trace capacity $traceCapacity, not the requested $requestedTraceCapacity; rerun -Phase Configure with the same -ExtendedConsumerTrace setting."}
    $sourceBefore=Get-SourceSnapshot
    $boostHeader=Join-Path $boost 'boost/asio/detail/winapp_thread.hpp'
    if((Get-FileHash -LiteralPath $boostHeader).Hash -ne '8C5041563EA473860AB26CD2AF21D1ADC5114DCD618F61B312AB6458F8088577'){throw 'Required Boost WinApp join patch is absent or changed'}
    Invoke-CMake @('--build',$build,'--config',$Configuration,'--parallel','4') 'build'
    $sourceAfter=Get-SourceSnapshot
    if(($sourceBefore|ConvertTo-Json -Compress) -ne ($sourceAfter|ConvertTo-Json -Compress)){throw 'Native source changed during build; rebuild before packaging.'}
    foreach($name in @('Stremio.NativeTorrent.dll','Stremio.NativeTorrent.pdb')){Copy-Item -LiteralPath (Join-Path $build "$Configuration/$name") -Destination $output}
    foreach($name in @('libcrypto-3-x64.dll','libssl-3-x64.dll')){Copy-Item -LiteralPath (Join-Path $openssl "bin/$name") -Destination $output}
    if($HostTests){
        Copy-Item -LiteralPath (Join-Path $build "$Configuration/BoundedStoreTests.exe") -Destination $output
        $appCrt=Join-Path $deps 'vclibs'
        New-Item -ItemType Directory -Force $appCrt | Out-Null
        & tar -xf 'C:/Program Files (x86)/Microsoft SDKs/Windows Kits/10/ExtensionSDKs/Microsoft.VCLibs/14.0/Appx/Retail/x64/Microsoft.VCLibs.x64.14.00.appx' -C $appCrt
        if($LASTEXITCODE -ne 0){throw 'Host test AppCRT extraction failed'}
        Copy-Item (Join-Path $appCrt '*.dll') -Destination $output
    }
    $binaryHashes=[ordered]@{}
    foreach($name in @('Stremio.NativeTorrent.dll','Stremio.NativeTorrent.pdb','libcrypto-3-x64.dll','libssl-3-x64.dll')){
        $binaryHashes[$name]=(Get-FileHash -LiteralPath (Join-Path $output $name) -Algorithm SHA256).Hash
    }
    $manifest=[ordered]@{
        builtUtc=[DateTime]::UtcNow.ToString('O'); platform=$(if($HostTests){'Windows desktop test'}else{'WindowsStore x64'});
        configuration=$Configuration;libtorrentCommit=$pinnedCommit;trySignalCommit=$trySignalCommit;
        consumerOrphanBudget=$ConsumerOrphanBudget;
        schedulerTraceCapacity=$traceCapacity;
        boostVersion='1.91.0';boostArchiveSha256='9446C37FD86FECD95254EBE5D368A66EF9B09CEC4592B2746979076657E24E65';
        boostPatchedHeaderSha256=(Get-FileHash -LiteralPath $boostHeader).Hash;
        libtorrentPatchedSessionSourceSha256=(Get-FileHash -LiteralPath (Join-Path $source 'src/session_impl.cpp')).Hash;
        cmakeExecutable=$CMakePath;cmakeVersion=(& $CMakePath --version | Select-Object -First 1);
        generator='Visual Studio 18 2026';toolset='v145';windowsSdk='10.0.26100.0';windowsMinVersion='10.0.19041.0';
        cmakeCacheSha256=(Get-FileHash -LiteralPath $cacheFile).Hash;
        sourceHashes=$sourceAfter;binaryHashes=$binaryHashes;
        features=@('static libtorrent in C ABI DLL','WebTorrent OFF','I2P OFF','DHT ON','streaming ON','logging ON','OpenSSL x64-uwp','UWP read-only system ROOT import','explicit consumer-piece recovery','MSVC /MP4','Release PDB /Zi /DEBUG /OPT:REF /OPT:ICF')
    }
    $manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $output 'build-manifest.json')
    Get-FileHash -LiteralPath (Join-Path $output 'Stremio.NativeTorrent.dll') -Algorithm SHA256
}
} finally {
    if($restoreBudget){ & $budgetHelper -LibtorrentRoot $source -Budget 1 }
}
