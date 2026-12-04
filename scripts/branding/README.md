# Application branding

The SVG sources are copied from the project's local Stremio reference checkouts:

- `stremio-icon.svg`: `stremio-brand/logos/SVG/stremio-logo-icon-only-fullcolor.svg`
- `stremio-horizontal-white.svg`: `stremio-brand/logos/SVG/stremio-logo-horizontal-white.svg`
- `stremio-symbol-white.svg`: `stremio-icons/icons/symbol.svg`

Upstream: [Stremio brand assets](https://github.com/Stremio/stremio-brand) and
[Stremio icons](https://github.com/Stremio/stremio-icons). Keeping the vectors here
allows regeneration without the ignored reference checkouts or installed fonts.

The generated files in `Assets` are committed, so normal app builds do not need
Node.js or Sharp. To regenerate with Node.js and Sharp 0.35.4:

```powershell
npm install --prefix .tmp/icon-tools --no-save --package-lock=false sharp@0.35.4
$env:NODE_PATH = (Resolve-Path .tmp/icon-tools/node_modules).Path
node scripts/generate-app-icons.cjs
```

All PNGs are rendered directly from vectors at their final size. The output includes
100%, 125%, 150%, 200% and 400% variants, explicit taskbar/Start target sizes with
light and dark unplated variants, and a multi-resolution executable ICO. The
unqualified `StoreLogo.png` is the 100% fallback. The optional lock-screen badge
remains unreferenced; no lock-screen capability is requested.

Both application manifests use `#0C0B11` behind the transparent tile and splash
artwork, matching the dark end of `StremioBackgroundBrush`. The horizontal white
wordmark is intended for that background. Package identity, versions and protocol
registrations are independent of these assets.

Windows selects the qualified PNGs through the base names in the manifest:
[Microsoft icon guidance](https://learn.microsoft.com/en-us/windows/apps/design/iconography/app-icon-construction).
