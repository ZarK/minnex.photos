#!/usr/bin/env node
/**
 * Deterministic Arch / Omarchy PKGBUILD generator for minnex-photos-bin (desktop)
 * and minnex-photos-server-bin (Electron-free headless server) across x86_64 and aarch64.
 */
import fs from "node:fs";
import path from "node:path";
import { pathToFileURL } from "node:url";

const SHA256_RE = /^[0-9a-f]{64}$/i;

function assertSha(value, label) {
	if (typeof value !== "string" || !SHA256_RE.test(value.trim())) {
		throw new Error(
			`Invalid SHA-256 digest for ${label}: must be 64 hex characters.`,
		);
	}
	return value.trim().toLowerCase();
}

export function buildDesktopPkgbuild({
	version,
	releaseBaseUrl,
	sha256X64,
	sha256Arm64,
}) {
	const pkgver = version.replace(/-/g, "_");
	const x64Hash = assertSha(sha256X64, "desktop linux-x64");
	const armHash = assertSha(sha256Arm64, "desktop linux-arm64");
	const base = releaseBaseUrl.replace(/\/+$/, "");

	return [
		"# Maintainer: Tjalve Aarflot",
		"pkgname=minnex-photos-bin",
		`pkgver=${pkgver}`,
		"pkgrel=1",
		'pkgdesc="Local-first photo library with bundled media tools (desktop)"',
		"arch=('x86_64' 'aarch64')",
		'url="https://minnex.app/photos"',
		"license=('custom:Stage0-Evaluation')",
		"depends=('gtk3' 'nss' 'alsa-lib' 'libssl.so=3-64' 'icu' 'perl')",
		"provides=('minnex-photos')",
		"conflicts=('minnex-photos')",
		`source_x86_64=("${base}/Minnex.Photos-${version}-linux-x64.pkg.tar.zst")`,
		`source_aarch64=("${base}/Minnex.Photos-${version}-linux-arm64.pkg.tar.zst")`,
		`sha256sums_x86_64=('${x64Hash}')`,
		`sha256sums_aarch64=('${armHash}')`,
		"options=('!strip')",
		"",
		"package() {",
		'  cp -a "$srcdir/opt" "$pkgdir/opt"',
		'  cp -a "$srcdir/usr" "$pkgdir/usr"',
		"}",
		"",
	].join("\n");
}

export function buildServerPkgbuild({
	version,
	releaseBaseUrl,
	sha256X64,
	sha256Arm64,
}) {
	const pkgver = version.replace(/-/g, "_");
	const x64Hash = assertSha(sha256X64, "server linux-x64");
	const armHash = assertSha(sha256Arm64, "server linux-arm64");
	const base = releaseBaseUrl.replace(/\/+$/, "");

	return [
		"# Maintainer: Tjalve Aarflot",
		"pkgname=minnex-photos-server-bin",
		`pkgver=${pkgver}`,
		"pkgrel=1",
		'pkgdesc="Minnex Photos headless engine and CLI (server-only)"',
		"arch=('x86_64' 'aarch64')",
		'url="https://minnex.app/photos"',
		"license=('custom:Stage0-Evaluation')",
		"depends=('glibc' 'gcc-libs' 'libssl.so=3-64' 'icu' 'zlib' 'perl')",
		"provides=('minnex-photos-server')",
		"conflicts=('minnex-photos-server')",
		`source_x86_64=("${base}/Minnex.Photos.Server-${version}-linux-x64.pkg.tar.zst")`,
		`source_aarch64=("${base}/Minnex.Photos.Server-${version}-linux-arm64.pkg.tar.zst")`,
		`sha256sums_x86_64=('${x64Hash}')`,
		`sha256sums_aarch64=('${armHash}')`,
		"options=('!strip')",
		"",
		"package() {",
		'  cp -a "$srcdir/opt" "$pkgdir/opt"',
		'  cp -a "$srcdir/usr" "$pkgdir/usr"',
		"}",
		"",
	].join("\n");
}

export function writePkgbuilds({ outDir, version, releaseBaseUrl, checksums }) {
	fs.mkdirSync(outDir, { recursive: true });
	const desktopText = buildDesktopPkgbuild({
		version,
		releaseBaseUrl,
		sha256X64: checksums[`Minnex.Photos-${version}-linux-x64.pkg.tar.zst`],
		sha256Arm64: checksums[`Minnex.Photos-${version}-linux-arm64.pkg.tar.zst`],
	});
	const serverText = buildServerPkgbuild({
		version,
		releaseBaseUrl,
		sha256X64:
			checksums[`Minnex.Photos.Server-${version}-linux-x64.pkg.tar.zst`],
		sha256Arm64:
			checksums[`Minnex.Photos.Server-${version}-linux-arm64.pkg.tar.zst`],
	});

	const desktopFile = path.join(outDir, "minnex-photos-bin.PKGBUILD");
	const serverFile = path.join(outDir, "minnex-photos-server-bin.PKGBUILD");
	fs.writeFileSync(desktopFile, desktopText, "utf8");
	fs.writeFileSync(serverFile, serverText, "utf8");
	return { desktopFile, serverFile, desktopText, serverText };
}

if (
	process.argv[1] &&
	import.meta.url === pathToFileURL(path.resolve(process.argv[1])).href
) {
	const args = process.argv.slice(2);
	let outDir = null;
	let version = null;
	let releaseBaseUrl = null;
	let sumsFile = null;
	for (let i = 0; i < args.length; i++) {
		if (args[i] === "--out" && i + 1 < args.length) outDir = args[++i];
		else if (args[i] === "--version" && i + 1 < args.length)
			version = args[++i];
		else if (args[i] === "--base-url" && i + 1 < args.length)
			releaseBaseUrl = args[++i];
		else if (args[i] === "--sums" && i + 1 < args.length) sumsFile = args[++i];
	}
	if (!outDir || !version || !releaseBaseUrl || !sumsFile) {
		console.error(
			"Usage: node scripts/release/generate-pkgbuilds.mjs --out <dir> --version <ver> --base-url <url> --sums <SHA256SUMS.txt>",
		);
		process.exit(2);
	}
	const checksums = {};
	for (const line of fs.readFileSync(sumsFile, "utf8").split(/\r?\n/)) {
		const m = /^([0-9a-f]{64})\s+\*?(.+)$/i.exec(line.trim());
		if (m) checksums[m[2].trim()] = m[1].toLowerCase();
	}
	const res = writePkgbuilds({ outDir, version, releaseBaseUrl, checksums });
	console.log(
		`Wrote PKGBUILDs: ${path.basename(res.desktopFile)}, ${path.basename(res.serverFile)}`,
	);
}
