# Stremio for Xbox

A native Stremio client for Xbox and Windows. It is a UWP app on .NET 10 with
NativeAOT, and it aims for parity with the official Stremio shell. Torrent
streams play through a bundled libtorrent engine with a bounded on-disk cache.

## Releasing Stremio for Xbox

Build the root `Stremio.csproj`. The Production package is **Stremio**: identity `6c35655a-f557-4a44-9054-6da329aeb9b3`, publisher `CN=mcans`, protocol `stremio:`. On Xbox an older Stremio Production installation can be updated in place; QA has a different identity. Do not uninstall to perform an update. Desktop development uses QA.

For a Dev Mode candidate run `pwsh scripts/build-xbox-msix.ps1 -Configuration Release -Channel Production`. Sign the resulting x64 MSIX using a code-signing certificate matching `CN=mcans` and verify it with `scripts/verify-xbox-msix-signature.ps1` against its public `.cer`. In Xbox Device Portal install the signed MSIX together with `Dependencies/x64/Microsoft.VCLibs.x64.14.00.appx` if that framework is missing. Never distribute a private signing key, device evidence, or a ZIP of this working repository.

`python scripts/build-release-source.py stremio` assembles `artifacts/Stremio-source.zip` from an exact list of Production build inputs. It omits Git history, console addresses, credentials, research captures and private QA data. Use the `Stremio.csproj` entry point and the build prerequisites below; the source snapshot is not a copy of the full development solution.

Before public distribution, confirm the rights to the Stremio name and bundled artwork and satisfy the source and notice obligations in [the third-party notices](third_party/third-party-asset-notices.md). For a Store submission use the app's actual Partner Center association with `pwsh scripts/build-xbox-msix.ps1 -Distribution Store -StoreIdentityPath <path>`. Dev Mode signing is not Store certification; the restricted `hevcPlayback` capability is subject to review.

Use `Package.StoreAssociation.xml` from Partner Center for the registered app. An identity JSON is also accepted: it must include `Package/Identity/Name`, `Package/Identity/Publisher`, `Package/Properties/PublisherDisplayName` and a `ReservedNames` array containing `Stremio`. Keep that file outside the repository. A Store build returns an unsigned `.msixupload`, not an installer.

On the same signed Production MSIX, check both clean installation and updating an earlier Production version. With a disposable account, verify offline local sign-out and a clean relaunch, suspend during a pending next-episode lookup, and leave a newly selected episode before its first progress tick. Desktop or QA results do not establish these Xbox checks.

## Repository layout

| Path | Contents |
|---|---|
| `App.xaml*`, `MainPage*` | App startup and the shell UI (XAML plus code-behind partials) |
| `Core/` | Platform-independent logic: addon protocol, account sync, library, settings, playback and torrent policy |
| `Platform/` | Windows glue: playback service, WinHTTP transport, storage |
| `Presentation/` | Shell view models and subtitle presentation |
| `NativeTorrent/` | C ABI DLL over libtorrent 2.1 with a bounded storage backend |
| `NativeImageTransport/` | Native HTTPS image downloader (curl/OpenSSL via vcpkg) |
| `scripts/` | Release builds, packaging and verification |
| `Strings/` | Resources for 51 locales generated from the official translations |

## Prerequisites

- Windows 11 with Visual Studio 18 (2026) Community. It needs the .NET, Universal Windows Platform and C++ desktop workloads, and Windows SDK 10.0.26100. The native build uses Community's bundled CMake by default; with another edition, pass `-CMakePath` to `scripts/build-libtorrent-native.ps1`.
- .NET SDK 10.0.403 or a later 10.0.4xx patch. [`global.json`](global.json) sets this minimum and keeps latest-patch roll-forward.
- PowerShell 7 (`pwsh`). The build invokes it for the native engine and package checks.
- The `x64-uwp` vcpkg dependencies of `NativeImageTransport/`. Install them once with the Visual Studio bundled vcpkg, from the `NativeImageTransport` folder:
  `vcpkg install --triplet x64-uwp`

The native torrent build clones libtorrent at a pinned commit and downloads Boost 1.91. Both go into `NativeTorrent/.deps`, and the Boost archive is hash-checked. The build then applies the hash-guarded patches in `NativeTorrent/patches`.

The SDK floor supplies NativeAOT compiler/runtime 10.0.14, which fixes
[CVE-2026-111497 (Brotli out-of-bounds write)](https://github.com/advisories/GHSA-p3jp-9v83-76w9).
Do not suppress NU1903 or override only the compiler package: the matching
NativeAOT runtime packs must also be updated. SDK discovery first uses the
global installation, then an optional repository-local `.dotnet/` installation
for machines without administrator access; that directory is ignored by Git.

## Building

On a fresh checkout, copy `Properties/launchSettings.example.json` to `Properties/launchSettings.json` before opening Visual Studio. Set the **Stremio Xbox** profile's remote machine locally. Git ignores this file. Device Portal scripts use that machine on HTTPS port 11443, or accept an explicit `-Portal` HTTPS origin.

Open `Stremio.csproj` in Visual Studio and pick a launch profile:

- **Stremio Desktop Development**: a QA build that runs on the desktop.
- **Stremio Xbox**: a QA build deployed to an Xbox in Dev Mode.

Building `Stremio.csproj` also builds both native DLLs.

There are two build channels. `Production` is the default. `QA` is set with `-p:StremioBuildChannel=QA` and uses its own package identity, the `stremio-xbox-qa` protocol and packaged playback fixtures. Torrent experiments (`-p:StremioTorrentExperiment=...`) are only allowed in QA builds.

To produce an unsigned Xbox MSIX package, run [`scripts/build-xbox-msix.ps1`](scripts/build-xbox-msix.ps1) with `-Configuration` and `-Channel`. Sign it with your test certificate before you install it, then check the signature with [`scripts/verify-xbox-msix-signature.ps1`](scripts/verify-xbox-msix-signature.ps1).

## Addon synchronization

**Sync Addons** treats the signed-in account's addon collection as authoritative,
matching the official client's pull behavior. Xbox applies its order, removals,
configuration URLs and manifest metadata; it does not merge in local-only addons.
Separate configuration URLs remain separate installations even when their manifest
IDs match. Install, uninstall and the Community installed indicator use the URL.

The complete URL list, including default addons and an explicitly empty collection,
is saved for restarts. Existing addon files are migrated without dropping their
configured URLs. A failed account request leaves the installed collection unchanged.

## Testing

From the release checkout or source ZIP, check the bundled third-party notices and rebuild the reviewed source archive:

```powershell
pwsh -NoProfile -File scripts/tests/verify-third-party-notices.tests.ps1
python scripts/build-release-source.py stremio
```

The managed and native host test suites and device QA tools are part of the development workspace, not this source distribution. For Xbox acceptance, test the signed MSIX as described under [Releasing Stremio for Xbox](#releasing-stremio-for-xbox).

## Documentation

Device validation logs, design captures and QA notes stay in the local, Git-ignored `docs/` folder. The [third-party notices](third_party/third-party-asset-notices.md) and `NativeTorrent/licenses/` are release inputs and remain outside it.
