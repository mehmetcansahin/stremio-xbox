# Third-party notices

Stremio for Xbox packages the third-party material listed here. Each item keeps
its own terms; nothing in this file licenses the application itself. The
license texts are kept in the repository and packaged under the application
package's `Licenses/` folder:

| Repository file | Package path |
| --- | --- |
| `third_party/third-party-asset-notices.md` (this file) | `Licenses/third-party-asset-notices.md` |
| `third_party/licenses/*` | `Licenses/ThirdParty/` |
| `third_party/StremioReference/stremio-web/LICENSE.md` | `Licenses/ThirdParty/stremio-web-LICENSE.md` |
| `NativeImageTransport/licenses/*` | `Licenses/NativeImageTransport/` |
| `NativeTorrent/licenses/*` | `Licenses/NativeTorrent/` |

`scripts/tests/verify-third-party-notices.tests.ps1` checks these texts against
their sources and that every packaged third-party file is listed here.

## Stremio brand artwork

The application icon, tiles and splash screen are rendered by
`scripts/generate-app-icons.cjs` from unmodified SVGs of the
[Stremio brand assets](https://github.com/Stremio/stremio-brand) repository at
commit `3f3743087b11e81374cf943aaf1e041af1c97ee3`, copied into
`scripts/branding/`:

| Source | Copy | Packaged files |
| --- | --- | --- |
| `logos/SVG/stremio-logo-icon-only-fullcolor.svg` | `scripts/branding/stremio-icon.svg` | `Assets/Stremio.ico` (also the executable's icon), `Assets/Square44x44Logo.*`, `Square71x71Logo.*`, `Square150x150Logo.*`, `Square310x310Logo.*`, `StoreLogo*.png` |
| `logos/SVG/stremio-logo-horizontal-white.svg` | `scripts/branding/stremio-horizontal-white.svg` | `Assets/Wide310x150Logo.*`, `SplashScreen.*` |

That repository contains no license file or license declaration, so no license
text is packaged for these files.

`Assets/LockScreenLogo.scale-200.png` is rendered from
`scripts/branding/stremio-symbol-white.svg`, an unmodified copy of the `symbol`
icon of `@stremio/stremio-icons` (see [Icons](#icons-stremiostremio-icons)).

## Stremio symbol

The package's `Assets/StremioSymbol.png` is an unmodified copy of
`assets/images/stremio_symbol.png` from
[stremio-web](https://github.com/Stremio/stremio-web) at commit
`1748dc1a3e95f0eb0d171f78aedb536e7df7cd61`; the build links it from
`third_party/StremioReference/stremio-web/assets/images/stremio_symbol.png`.
stremio-web's README states "Copyright © 2017-2026 Smart Code OOD. Released
under the GPL-2.0 license", and its package manifest declares `gpl-2.0`. The
image is distributed under that license, the GNU General Public License
version 2, not under a permissive license. The repository's unmodified
`LICENSE.md` is packaged as `Licenses/ThirdParty/stremio-web-LICENSE.md`.

## Icons: `@stremio/stremio-icons`

Source: [`@stremio/stremio-icons`](https://github.com/Stremio/stremio-icons)
v5.12.0, commit `9c87053261af72dd982178d0c5efb26f45df29b9`. The package
manifest names Smart Code Ltd. as the author and declares the MIT license; the
repository has no separate license file. License:
`third_party/licenses/stremio-icons-MIT.txt`.

Files that use the package's SVG paths:

| File | Package icon |
| --- | --- |
| `Assets/NavIcons/home-outline.svg`, `home-selected.svg` | `home-outline`, `home` |
| `Assets/NavIcons/discover-outline.svg`, `discover-selected.svg` | `discover-outline`, `discover` |
| `Assets/NavIcons/library-outline.svg`, `library-selected.svg` | `library-outline`, `library` |
| `Assets/NavIcons/calendar-outline.svg`, `calendar-selected.svg` | `calendar-outline`, `calendar` |
| `Assets/NavIcons/addons-outline.svg`, `addons-selected.svg` | `addons-outline`, `addons` |
| `Assets/NavIcons/settings-outline.svg`, `settings-selected.svg` | `settings-outline`, `settings` |
| `Assets/Icons/settings-subtitles.svg`, `settings-audio.svg`, `settings-controls.svg`, `settings-autoplay.svg`, `settings-advanced.svg` | `subtitles`, `volume-medium`, `remote`, `play`, `glasses` |
| `Assets/Icons/search.svg`, `close.svg`, `maximize.svg`, `chevron-down.svg`, `help.svg`, `settings.svg`, `notifications.svg`, `magnet-link.svg`, `addons-outline.svg` | the icons of the same names |
| `Assets/Icons/heart.svg`, `heart-outline.svg`, `thumbs-up.svg`, `thumbs-up-outline.svg` | the icons of the same names |
| `Assets/Icons/play.svg`, `eye.svg`, `eye-off.svg`, `add-to-library.svg`, `remove-from-library.svg` | the icons of the same names |
| `Assets/Icons/person-outline.svg`, `person-outline-accent.svg` | `person-outline` |
| `Assets/Icons/checkmark-on-success.svg` | `checkmark` |
| `Assets/Icons/trailer.png` | `trailer`, a white 48×48 px raster |
| `Assets/LockScreenLogo.scale-200.png` | `symbol`, a white 48×48 px raster |

The path data is unchanged. The navigation rail's selected variants replace
`currentColor` with the measured Stremio accent; the outline variants keep the
official path with the shell's measured muted opacity. The other SVGs use a
fixed white (`white` or `#FFFFFF`) where the package uses `currentColor` or
`white`, except that `checkmark-on-success.svg` uses the badge's dark
`#0C0B11` and `person-outline-accent.svg` the profile menu's accent
`#A18CFF`, and drop the root `width`/`height` where they kept an icon
from rendering on Xbox. The player control icons `Assets/Icons/player-*.svg`
do not use this package's paths.

## Translations: `stremio-translations`

Source: [`stremio-translations`](https://github.com/Stremio/stremio-translations)
1.53.2, commit `3448e9bfabbb5ae5705619fd1a88d549945af13a`. Its package manifest
names Ivo Georgiev as the author and declares the MIT license; the repository
has no separate license file. License:
`third_party/licenses/stremio-translations-MIT.txt`.

`scripts/generate-official-localization.py` copies the upstream translations of
the strings this app shares with the official clients into
`Strings/*/Resources.resw`, which the build compiles into the package's
`resources.pri`. The same files also hold reviewed corrections of upstream
values and translations written for this app.

## Font: Plus Jakarta Sans

Plus Jakarta Sans was designed by Gumpita Rahayu (Tokotype) and is licensed
under the SIL Open Font License 1.1. Copyright 2020 The Plus Jakarta Sans
Project Authors (<https://github.com/tokotype/PlusJakartaSans>). The font has
no Reserved Font Name.

- The source font is `assets/fonts/PlusJakartaSans.ttf` of stremio-web at
  commit `1748dc1a3e95f0eb0d171f78aedb536e7df7cd61`, kept at
  `third_party/StremioReference/stremio-web/assets/fonts/PlusJakartaSans.ttf`.
  Its `name` table carries the copyright notice and the OFL reference (name
  IDs 0, 13 and 14).
- `third_party/licenses/PlusJakartaSans-OFL.txt` is the upstream `OFL.txt`,
  byte for byte (Git blob `ea69b0ca12a02556c436680ea0a159efb7a748fa` in
  [tokotype/PlusJakartaSans](https://github.com/tokotype/PlusJakartaSans/blob/f4e0ebe9a83d6d80eeedf3fc63dbd143623dcc7f/OFL.txt)).
- The packaged `Assets/Fonts/PlusJakartaSans.ttf` is a **Modified Version**
  under the OFL and remains under the OFL.

The modification: the packaged font is the source font with its three Greek
character mappings removed from the `cmap` table (U+0394 GREEK CAPITAL LETTER
DELTA, U+03A9 GREEK CAPITAL LETTER OMEGA, U+03C0 GREEK SMALL LETTER PI). The
font has no other Greek letters, so in Greek text those three were drawn in
Plus Jakarta Sans while the rest of each word fell back to the system font.
Without the mappings a whole Greek word falls back. Nothing else changes:
every other table (outlines, variation axes and `HVAR`, layout, `name`) is
byte-identical, `head.checkSumAdjustment` is recomputed, and the glyphs stay
in the file (U+2206 INCREMENT and U+2126 OHM SIGN still map to their own
glyphs). `scripts/generate-app-font.ps1` rebuilds the copy from the source
font, and `scripts/tests/verify-app-font-greek-coverage.tests.ps1` checks it.

| File | SHA-256 |
| --- | --- |
| `third_party/StremioReference/stremio-web/assets/fonts/PlusJakartaSans.ttf` (source, v2.006) | `CA8CEFD42D9D711CC864703355CB935DC9829E45D7C31F0AB5791CB8F77637C8` |
| `Assets/Fonts/PlusJakartaSans.ttf` (packaged copy) | `52F873EE925C08457461F1EB9C1A3BA4108C84006B100AF4A9B41778AC494F49` |

The copy keeps the family name, which the OFL allows because no Reserved Font
Name is declared, and keeps the copyright notice and OFL reference in its
`name` table.

## Native image transport: curl, OpenSSL and zlib

`NativeImageTransport/vcpkg.json` installs these libraries for `x64-uwp`
(vcpkg baseline `e03dc9b29710050cd1018bc5674688108658d327`); the package
contains them as DLLs.

| Component | Version | Package files | License |
| --- | --- | --- | --- |
| [curl](https://curl.se/) (feature `ssl`, no default features) | 8.20.0 | `libcurl.dll` | curl license, with the ISC notice for `inet_ntop.c`/`inet_pton.c`: `NativeImageTransport/licenses/curl.txt` |
| [OpenSSL](https://www.openssl.org/) | 3.6.2 | `libssl-3-x64.dll`, `libcrypto-3-x64.dll`, `legacy.dll` | Apache License 2.0: `NativeTorrent/licenses/OpenSSL-Apache-2.0.txt` |
| [zlib](https://zlib.net/) | 1.3.2 | `z.dll` | zlib license: `NativeImageTransport/licenses/zlib.txt` |

`curl.txt`, `zlib.txt` and `OpenSSL-Apache-2.0.txt` are the `copyright` files
vcpkg installs with those ports, unchanged. `Stremio.NativeImage.dll` links
curl, and the torrent engine uses the same OpenSSL DLLs.

## Native torrent engine

`Stremio.NativeTorrent.dll` is built from `NativeTorrent/`, contains the
components below and loads the OpenSSL DLLs listed above. The [native build script](../scripts/build-libtorrent-native.ps1) pins the source revisions and applies the [local patches](../NativeTorrent/patches/).

| Component | Version | License |
| --- | --- | --- |
| [libtorrent](https://github.com/arvidn/libtorrent) | 2.1.1 | BSD, with the notices for code libtorrent bundles: `NativeTorrent/licenses/libtorrent-BSD.txt` |
| try_signal | commit `105cce59972f925a33aa6b1c3109e4cd3caf583d` | BSD: `NativeTorrent/licenses/try_signal-BSD.txt` |
| [Boost](https://www.boost.org/) | 1.91.0 | Boost Software License 1.0: `NativeTorrent/licenses/Boost-1.0.txt` |
| [nlohmann/json](https://github.com/nlohmann/json) (vendored header) | 3.12.0 | MIT: `NativeTorrent/licenses/nlohmann-MIT.txt` |

The nlohmann/json header embeds code with its own notices, including a part of
Google Abseil under the Apache License 2.0; see
`NativeTorrent/licenses/nlohmann-embedded-notices.txt` and
`NativeTorrent/licenses/abseil-Apache-2.0.txt`.

## .NET runtime

The app is compiled with NativeAOT, which links the .NET runtime and libraries
into `Stremio.exe`. They are MIT-licensed by the .NET Foundation and
Contributors and include third-party components with their own notices.
`third_party/licenses/dotnet-runtime-LICENSE.txt` and
`third_party/licenses/dotnet-runtime-THIRD-PARTY-NOTICES.txt` are the
`LICENSE.TXT` and `THIRD-PARTY-NOTICES.TXT` of the
`Microsoft.NETCore.App.Runtime.NativeAOT.win-x64` 10.0.14 package, unchanged.

The Windows Runtime projections (`Microsoft.Windows.SDK.NET.Ref`
10.0.26100.57, including `WinRT.Runtime`) are also compiled into the
executable. Microsoft provides that package under the
[Windows SDK license terms](https://aka.ms/WinSDKLicenseURL).
