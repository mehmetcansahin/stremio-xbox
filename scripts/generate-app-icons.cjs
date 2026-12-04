// Run with Node.js and sharp available (see scripts/branding/README.md).
// Rasterize the checked-in brand vectors directly at every output size.
const fs = require('node:fs/promises');
const path = require('node:path');
const sharp = require('sharp');

const root = path.resolve(__dirname, '..');
const output = path.join(root, 'Assets');
const scales = [100, 125, 150, 200, 400];
const targetSizes = [16, 20, 24, 30, 32, 36, 40, 48, 60, 64, 72, 80, 96, 256];
const sources = {};
let generated = 0;

function canvas(source, width, height, artworkWidth) {
    const viewBox = source.match(/viewBox="([^"]+)"/)[1];
    const [, , sourceWidth, sourceHeight] = viewBox.split(/\s+/).map(Number);
    const artworkHeight = artworkWidth * sourceHeight / sourceWidth;
    const artwork = source.replace(/<svg\b[^>]*>/,
        `<svg x="${(width - artworkWidth) / 2}" y="${(height - artworkHeight) / 2}" ` +
        `width="${artworkWidth}" height="${artworkHeight}" viewBox="${viewBox}">`);
    return Buffer.from(`<svg xmlns="http://www.w3.org/2000/svg" ` +
        `xmlns:xlink="http://www.w3.org/1999/xlink" width="${width}" height="${height}">` +
        artwork + '</svg>');
}

async function png(source, width, height, artworkWidth) {
    return sharp(canvas(source, width, height, artworkWidth))
        .png({ compressionLevel: 9 }).toBuffer();
}

async function save(name, bytes) {
    await fs.writeFile(path.join(output, name), bytes);
    generated++;
}

async function main() {
    for (const [key, file] of Object.entries({
        icon: 'stremio-icon.svg',
        horizontal: 'stremio-horizontal-white.svg',
        badge: 'stremio-symbol-white.svg',
    })) {
        sources[key] = await fs.readFile(path.join(__dirname, 'branding', file), 'utf8');
    }
    await fs.mkdir(output, { recursive: true });

    // Base dimensions are UWP logical pixels; resource qualifiers select the scale.
    const assets = [
        ['Square44x44Logo', 44, 44, 36, 'icon'],
        ['Square71x71Logo', 71, 71, 48, 'icon'],
        ['Square150x150Logo', 150, 150, 96, 'icon'],
        ['Square310x310Logo', 310, 310, 160, 'icon'],
        ['Wide310x150Logo', 310, 150, 230, 'horizontal'],
        ['SplashScreen', 620, 300, 360, 'horizontal'],
        ['StoreLogo', 50, 50, 44, 'icon'],
    ];
    for (const [name, width, height, artworkWidth, source] of assets) {
        for (const scale of scales) {
            const factor = scale / 100;
            // Keep the existing unqualified StoreLogo.png as the 100% fallback.
            const suffix = name === 'StoreLogo' && scale === 100 ? '' : `.scale-${scale}`;
            await save(`${name}${suffix}.png`, await png(sources[source],
                Math.round(width * factor), Math.round(height * factor), artworkWidth * factor));
        }
    }

    const iconFrames = [];
    for (const size of targetSizes) {
        const bytes = await png(sources.icon, size, size, size - 2 * Math.max(1, Math.round(size / 32)));
        // Full-color artwork has contrast on both light and dark system surfaces.
        for (const variant of ['', '_altform-unplated', '_altform-lightunplated']) {
            await save(`Square44x44Logo.targetsize-${size}${variant}.png`, bytes);
        }
        iconFrames.push({ size, bytes });
    }

    // ICO directory with PNG frames, supported by Windows Vista and later.
    const directory = Buffer.alloc(6 + 16 * iconFrames.length);
    directory.writeUInt16LE(1, 2);
    directory.writeUInt16LE(iconFrames.length, 4);
    let offset = directory.length;
    iconFrames.forEach(({ size, bytes }, index) => {
        const entry = 6 + index * 16;
        directory[entry] = directory[entry + 1] = size === 256 ? 0 : size;
        directory.writeUInt16LE(1, entry + 4);
        directory.writeUInt16LE(32, entry + 6);
        directory.writeUInt32LE(bytes.length, entry + 8);
        directory.writeUInt32LE(offset, entry + 12);
        offset += bytes.length;
    });
    await save('Stremio.ico', Buffer.concat([directory, ...iconFrames.map(frame => frame.bytes)]));

    // Retain the template's optional badge asset as a white/transparent symbol.
    await save('LockScreenLogo.scale-200.png', await png(sources.badge, 48, 48, 48));
    console.log(`Generated ${generated} app icon, tile, store, splash and badge files in Assets.`);
}

main().catch(error => {
    console.error(error);
    process.exitCode = 1;
});
