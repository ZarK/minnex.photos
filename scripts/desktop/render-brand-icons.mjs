#!/usr/bin/env node
/**
 * Renders the Minnex Photos framed-landscape optical icon ladder (16..512 PNGs, icon.png, icon.ico, icon.icns)
 * and 24-bit uncompressed Windows NSIS installer artwork (installerSidebar.bmp, uninstallerSidebar.bmp, installerHeader.bmp)
 * using Electron's Chromium rasterizer and the bundled Literata serif font.
 */
import { spawnSync } from "node:child_process";
import fs from "node:fs";
import { createRequire } from "node:module";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

const SCRIPT_PATH = fileURLToPath(import.meta.url);
const REPO_ROOT = path.resolve(path.dirname(SCRIPT_PATH), "..", "..");

export const DISPLAY_ICON_SVG = `<svg xmlns="http://www.w3.org/2000/svg" width="512" height="512" viewBox="0 0 512 512">
  <title>Minnex.Photos app icon</title>
  <rect width="512" height="512" rx="116" fill="#f7f2e4"/>
  <rect x="6" y="6" width="500" height="500" rx="112" fill="none" stroke="#2a2118" stroke-opacity=".14" stroke-width="2"/>
  <g transform="translate(88 88) scale(14)">
    <circle cx="2.5" cy="16.4" r="0.48" fill="#2a2118"/>
    <path d="M2.5 16.4 L8.6 11.6 C11.4 9.6 11.6 6.6 8.6 6.6 C5.6 6.6 5.8 9.6 8.6 11.6 L12.2 15 L15 12.3 L21.5 16.7 V17.2 Q21.5 19.8 18.9 19.8 H5.1 Q2.5 19.8 2.5 17.2 V6.6 Q2.5 4 5.1 4 H18.9 Q21.5 4 21.5 6.6 V11.45" fill="none" stroke="#2a2118" stroke-width="0.95" stroke-linecap="round" stroke-linejoin="round"/>
    <circle cx="21.5" cy="13.85" r="1.25" fill="#a9761b"/>
  </g>
</svg>
`;

export const MEDIUM_ICON_SVG = `<svg xmlns="http://www.w3.org/2000/svg" width="512" height="512" viewBox="0 0 512 512">
  <title>Minnex.Photos app icon</title>
  <rect width="512" height="512" rx="116" fill="#f7f2e4"/>
  <rect x="6" y="6" width="500" height="500" rx="112" fill="none" stroke="#2a2118" stroke-opacity=".14" stroke-width="2"/>
  <g transform="translate(88 88) scale(14)">
    <circle cx="2.5" cy="16.4" r="0.62" fill="#2a2118"/>
    <path d="M2.5 16.4 L8.6 11.6 C11.4 9.6 11.6 6.6 8.6 6.6 C5.6 6.6 5.8 9.6 8.6 11.6 L12.2 15 L15 12.3 L21.5 16.7 V17.2 Q21.5 19.8 18.9 19.8 H5.1 Q2.5 19.8 2.5 17.2 V6.6 Q2.5 4 5.1 4 H18.9 Q21.5 4 21.5 6.6 V10.9" fill="none" stroke="#2a2118" stroke-width="1.25" stroke-linecap="round" stroke-linejoin="round"/>
    <circle cx="21.5" cy="13.6" r="1.4" fill="#a9761b"/>
  </g>
</svg>
`;

export const SMALL_ICON_SVG = `<svg xmlns="http://www.w3.org/2000/svg" width="512" height="512" viewBox="0 0 512 512">
  <title>Minnex.Photos app icon</title>
  <rect width="512" height="512" rx="116" fill="#f7f2e4"/>
  <g transform="translate(88 88) scale(14)">
    <path d="M2.5 15.6 L8 8.8 L12.6 14.6 L14.6 13 L21.5 18.2 Q21 19.8 19 19.8 H5 Q2.5 19.8 2.5 17.2 V6.6 Q2.5 4 5 4 H19 Q21.5 4 21.5 6.6 V8.0" fill="none" stroke="#2a2118" stroke-width="1.85" stroke-linecap="round" stroke-linejoin="round"/>
    <circle cx="21.5" cy="12.8" r="2.0" fill="#a9761b"/>
  </g>
</svg>
`;

export const OPTICAL_LADDER = Object.freeze([
	{ size: 16, master: "small" },
	{ size: 24, master: "small" },
	{ size: 32, master: "small" },
	{ size: 48, master: "medium" },
	{ size: 64, master: "medium" },
	{ size: 128, master: "display" },
	{ size: 256, master: "display" },
	{ size: 512, master: "display" },
]);

export const ICO_SIZES = Object.freeze([16, 32, 48, 256]);

export function readPngDimensions(png) {
	if (
		!Buffer.isBuffer(png) ||
		png.length < 24 ||
		png.readUInt32BE(0) !== 0x89504e47
	) {
		throw new Error("Buffer is not a valid PNG.");
	}
	return { width: png.readUInt32BE(16), height: png.readUInt32BE(20) };
}

export function buildIco(pngs) {
	const header = Buffer.alloc(6 + pngs.length * 16);
	header.writeUInt16LE(0, 0);
	header.writeUInt16LE(1, 2);
	header.writeUInt16LE(pngs.length, 4);
	const parts = [header];
	let offset = header.length;
	pngs.forEach((png, index) => {
		const { width, height } = readPngDimensions(png);
		const entry = 6 + index * 16;
		header.writeUInt8(width >= 256 ? 0 : width, entry);
		header.writeUInt8(height >= 256 ? 0 : height, entry + 1);
		header.writeUInt8(0, entry + 2);
		header.writeUInt8(0, entry + 3);
		header.writeUInt16LE(1, entry + 4);
		header.writeUInt16LE(32, entry + 6);
		header.writeUInt32LE(png.length, entry + 8);
		header.writeUInt32LE(offset, entry + 12);
		parts.push(png);
		offset += png.length;
	});
	return Buffer.concat(parts);
}

export function buildIcns(icons) {
	const chunks = [];
	for (const [type, png] of Object.entries(icons)) {
		readPngDimensions(png);
		const header = Buffer.alloc(8);
		header.write(type, 0, 4, "ascii");
		header.writeUInt32BE(8 + png.length, 4);
		chunks.push(header, png);
	}
	const body = Buffer.concat(chunks);
	const file = Buffer.alloc(8 + body.length);
	file.write("icns", 0, 4, "ascii");
	file.writeUInt32BE(file.length, 4);
	body.copy(file, 8);
	return file;
}

/**
 * Encodes top-down RGBA pixel bytes into a classic 24-bit uncompressed BI_RGB Windows BMP
 * (14-byte BITMAPFILEHEADER + 40-byte BITMAPINFOHEADER + bottom-up 4-byte-padded BGR rows).
 */
export function encodeBmp24({ width, height, rgba }) {
	if (
		!Number.isInteger(width) ||
		width <= 0 ||
		!Number.isInteger(height) ||
		height <= 0
	) {
		throw new Error(`Invalid BMP dimensions ${width}x${height}.`);
	}
	if (!Buffer.isBuffer(rgba) && !(rgba instanceof Uint8Array)) {
		throw new Error("BMP encoder requires an RGBA byte array.");
	}
	if (rgba.length !== width * height * 4) {
		throw new Error(
			`Expected ${width * height * 4} RGBA bytes, got ${rgba.length}.`,
		);
	}
	const rowStride = Math.ceil((width * 3) / 4) * 4;
	const imageBytes = rowStride * height;
	const fileSize = 54 + imageBytes;
	const out = Buffer.alloc(fileSize, 0);

	// BITMAPFILEHEADER (14 bytes)
	out.write("BM", 0, 2, "ascii");
	out.writeUInt32LE(fileSize, 2);
	out.writeUInt32LE(0, 6);
	out.writeUInt32LE(54, 10);

	// BITMAPINFOHEADER (40 bytes)
	out.writeUInt32LE(40, 14);
	out.writeInt32LE(width, 18);
	out.writeInt32LE(height, 22);
	out.writeUInt16LE(1, 26);
	out.writeUInt16LE(24, 28);
	out.writeUInt32LE(0, 30); // BI_RGB
	out.writeUInt32LE(imageBytes, 34);
	out.writeInt32LE(2835, 38); // 72 DPI
	out.writeInt32LE(2835, 42);
	out.writeUInt32LE(0, 46);
	out.writeUInt32LE(0, 50);

	for (let bmpRow = 0; bmpRow < height; bmpRow++) {
		const srcY = height - 1 - bmpRow;
		const rowOffset = 54 + bmpRow * rowStride;
		for (let x = 0; x < width; x++) {
			const srcIdx = (srcY * width + x) * 4;
			const dstIdx = rowOffset + x * 3;
			out[dstIdx] = rgba[srcIdx + 2]; // Blue
			out[dstIdx + 1] = rgba[srcIdx + 1]; // Green
			out[dstIdx + 2] = rgba[srcIdx]; // Red
		}
	}
	return out;
}

async function runInsideElectron(outDir) {
	const electron = await import("electron");
	const { app, BrowserWindow } = electron.default ?? electron;
	const fontPath = path.join(
		REPO_ROOT,
		"apps",
		"web",
		"src",
		"ui",
		"fonts",
		"literata-latin-opsz-normal.woff2",
	);
	const fontBase64 = fs.readFileSync(fontPath).toString("base64");

	app.disableHardwareAcceleration();
	app.on("window-all-closed", () => {});
	await app.whenReady();

	const win = new BrowserWindow({
		width: 512,
		height: 512,
		show: false,
		webPreferences: {
			sandbox: true,
			contextIsolation: true,
		},
	});

	try {
		const html = `<!doctype html><html><head><meta charset="utf-8"><style>
@font-face {
  font-family: 'MinnexLiterata';
  font-style: normal;
  font-weight: 200 900;
  src: url(data:font/woff2;base64,${fontBase64}) format('woff2');
}
</style></head><body></body></html>`;
		await win.loadURL(
			`data:text/html;charset=utf-8,${encodeURIComponent(html)}`,
		);

		const payload = await win.webContents.executeJavaScript(`(async () => {
			await document.fonts.load('600 18px MinnexLiterata');
			await document.fonts.ready;

			const masters = ${JSON.stringify({
				display: DISPLAY_ICON_SVG,
				medium: MEDIUM_ICON_SVG,
				small: SMALL_ICON_SVG,
			})};
			const ladder = ${JSON.stringify(OPTICAL_LADDER)};

			async function loadSvgImage(svgText) {
				const img = new Image();
				await new Promise((resolve, reject) => {
					img.onload = resolve;
					img.onerror = () => reject(new Error('Failed to load SVG master'));
					img.src = 'data:image/svg+xml;charset=utf-8,' + encodeURIComponent(svgText);
				});
				return img;
			}

			const loaded = {
				display: await loadSvgImage(masters.display),
				medium: await loadSvgImage(masters.medium),
				small: await loadSvgImage(masters.small),
			};

			const pngDataUrls = {};
			for (const { size, master } of ladder) {
				const canvas = document.createElement('canvas');
				canvas.width = size;
				canvas.height = size;
				const ctx = canvas.getContext('2d');
				ctx.imageSmoothingEnabled = true;
				ctx.imageSmoothingQuality = 'high';
				ctx.drawImage(loaded[master], 0, 0, size, size);
				pngDataUrls[size] = canvas.toDataURL('image/png');
			}

			// NSIS sidebar (164x314): #f2ebdb parchment ground, #f7f2e4 rounded framed-landscape tile,
			// and minnex.photos Literata serif wordmark with #a9761b baseline waypoint dot.
			const sidebarCanvas = document.createElement('canvas');
			sidebarCanvas.width = 164;
			sidebarCanvas.height = 314;
			const sctx = sidebarCanvas.getContext('2d');
			sctx.imageSmoothingEnabled = true;
			sctx.imageSmoothingQuality = 'high';
			sctx.fillStyle = '#f2ebdb';
			sctx.fillRect(0, 0, 164, 314);

			const tileSize = 96;
			const tileX = Math.round((164 - tileSize) / 2);
			const tileY = 74;
			sctx.drawImage(loaded.medium, tileX, tileY, tileSize, tileSize);

			sctx.font = '600 17.5px MinnexLiterata, Georgia, serif';
			sctx.textBaseline = 'alphabetic';
			const leftWord = 'minnex';
			const rightWord = 'photos';
			const leftWidth = sctx.measureText(leftWord).width;
			const rightWidth = sctx.measureText(rightWord).width;
			const dotRadius = 2.35;
			const dotGap = 3.2;
			const totalWordWidth = leftWidth + dotGap * 2 + dotRadius * 2 + rightWidth;
			const startX = (164 - totalWordWidth) / 2;
			const baselineY = 200;

			sctx.fillStyle = '#2a2118';
			sctx.fillText(leftWord, startX, baselineY);
			const dotCx = startX + leftWidth + dotGap + dotRadius;
			const dotCy = baselineY - dotRadius + 0.35;
			sctx.fillStyle = '#a9761b';
			sctx.beginPath();
			sctx.arc(dotCx, dotCy, dotRadius, 0, Math.PI * 2);
			sctx.fill();
			sctx.fillStyle = '#2a2118';
			sctx.fillText(rightWord, dotCx + dotRadius + dotGap, baselineY);

			const sidebarRgba = Array.from(sctx.getImageData(0, 0, 164, 314).data);
			const sidebarPreviewPng = sidebarCanvas.toDataURL('image/png');

			// NSIS header (150x57): #ffffff ground blending seamlessly with NSIS header bar,
			// carrying the #f7f2e4 rounded small-master tile on the right.
			const headerCanvas = document.createElement('canvas');
			headerCanvas.width = 150;
			headerCanvas.height = 57;
			const hctx = headerCanvas.getContext('2d');
			hctx.imageSmoothingEnabled = true;
			hctx.imageSmoothingQuality = 'high';
			hctx.fillStyle = '#ffffff';
			hctx.fillRect(0, 0, 150, 57);
			const headerTile = 41;
			const headerX = 150 - headerTile - 11;
			const headerY = Math.round((57 - headerTile) / 2);
			hctx.drawImage(loaded.small, headerX, headerY, headerTile, headerTile);
			// Subtle hairline outline so the parchment tile sits cleanly on the white NSIS header bar.
			hctx.strokeStyle = 'rgba(42, 33, 24, 0.12)';
			hctx.lineWidth = 1;
			hctx.beginPath();
			hctx.roundRect(headerX + 0.5, headerY + 0.5, headerTile - 1, headerTile - 1, 9.3);
			hctx.stroke();

			const headerRgba = Array.from(hctx.getImageData(0, 0, 150, 57).data);
			const headerPreviewPng = headerCanvas.toDataURL('image/png');

			return { pngDataUrls, sidebarRgba, headerRgba, sidebarPreviewPng, headerPreviewPng };
		})()`);

		fs.mkdirSync(outDir, { recursive: true });
		fs.writeFileSync(path.join(outDir, "icon.svg"), DISPLAY_ICON_SVG, "utf8");

		const pngs = new Map();
		for (const { size } of OPTICAL_LADDER) {
			const base64 = String(payload.pngDataUrls[size]).split(",", 2)[1] ?? "";
			const buf = Buffer.from(base64, "base64");
			readPngDimensions(buf);
			pngs.set(size, buf);
			fs.writeFileSync(path.join(outDir, `${size}x${size}.png`), buf);
		}
		fs.writeFileSync(path.join(outDir, "icon.png"), pngs.get(512));
		fs.writeFileSync(
			path.join(outDir, "icon.ico"),
			buildIco(ICO_SIZES.map((s) => pngs.get(s))),
		);
		fs.writeFileSync(
			path.join(outDir, "icon.icns"),
			buildIcns({
				icp4: pngs.get(16),
				icp5: pngs.get(32),
				icp6: pngs.get(64),
				ic07: pngs.get(128),
				ic11: pngs.get(64),
				ic12: pngs.get(128),
				ic08: pngs.get(256),
				ic13: pngs.get(512),
				ic09: pngs.get(512),
			}),
		);

		const sidebarBmp = encodeBmp24({
			width: 164,
			height: 314,
			rgba: Buffer.from(payload.sidebarRgba),
		});
		const headerBmp = encodeBmp24({
			width: 150,
			height: 57,
			rgba: Buffer.from(payload.headerRgba),
		});
		fs.writeFileSync(path.join(outDir, "installerSidebar.bmp"), sidebarBmp);
		fs.writeFileSync(path.join(outDir, "uninstallerSidebar.bmp"), sidebarBmp);
		fs.writeFileSync(path.join(outDir, "installerHeader.bmp"), headerBmp);

		if (process.env.MINNEX_ICON_PREVIEW_DIR) {
			const previewDir = path.resolve(process.env.MINNEX_ICON_PREVIEW_DIR);
			fs.mkdirSync(previewDir, { recursive: true });
			fs.writeFileSync(
				path.join(previewDir, "installerSidebar-preview.png"),
				Buffer.from(payload.sidebarPreviewPng.split(",", 2)[1], "base64"),
			);
			fs.writeFileSync(
				path.join(previewDir, "installerHeader-preview.png"),
				Buffer.from(payload.headerPreviewPng.split(",", 2)[1], "base64"),
			);
		}
	} finally {
		win.destroy();
	}
	app.exit(0);
}

if (
	process.argv[1] &&
	import.meta.url === pathToFileURL(path.resolve(process.argv[1])).href
) {
	const args = process.argv.slice(2);
	let outDir = path.join(REPO_ROOT, "apps", "desktop", "icons");
	let webIconPath = path.join(REPO_ROOT, "apps", "web", "src", "icon.svg");
	for (let i = 0; i < args.length; i++) {
		if (args[i] === "--out" && i + 1 < args.length) {
			outDir = path.resolve(args[++i]);
		} else if (args[i] === "--web-icon" && i + 1 < args.length) {
			webIconPath = path.resolve(args[++i]);
		}
	}

	if (process.versions.electron) {
		const deadline = setTimeout(() => {
			console.error("Timed out rendering brand icons inside Electron.");
			process.exit(1);
		}, 15_000);
		deadline.unref();
		runInsideElectron(outDir)
			.then(() => {
				clearTimeout(deadline);
			})
			.catch((err) => {
				clearTimeout(deadline);
				console.error(err);
				process.exit(1);
			});
	} else {
		fs.writeFileSync(webIconPath, SMALL_ICON_SVG, "utf8");
		const require = createRequire(import.meta.url);
		const electronBinary = require("electron");
		const { ELECTRON_RUN_AS_NODE: _omitRunAsNode, ...env } = process.env;
		const res = spawnSync(
			electronBinary,
			[SCRIPT_PATH, "--out", outDir, "--web-icon", webIconPath],
			{ stdio: "inherit", env, timeout: 60_000 },
		);
		if (res.error) {
			console.error(
				`Failed to render brand icons via Electron: ${res.error.message}`,
			);
			process.exit(1);
		}
		process.exit(res.status ?? 1);
	}
}
