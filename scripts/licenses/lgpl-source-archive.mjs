#!/usr/bin/env node
/**
 * Deterministic LGPL source archive builder and verifier for libvips (LGPL-3.0-or-later)
 * and FFmpeg (LGPL-2.1-or-later). Produces reproducible tar.gz archives with sorted entries,
 * fixed timestamps, and SHA-256 checksums matching the exact packaged versions.
 */
import crypto from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import zlib from "node:zlib";
import { validateFfmpegBuildConf } from "../sidecar/stage-tools.mjs";

const SCRIPT_DIR = path.dirname(fileURLToPath(import.meta.url));
export const REPO_ROOT = path.resolve(SCRIPT_DIR, "..", "..");

/** Reads the exact NetVips.Native libvips version from project.assets.json or .csproj. */
export function readPackagedLibvipsVersion(repoRoot = REPO_ROOT) {
	const assetsPath = path.join(repoRoot, "sidecar", "Minnex.Photos.Sidecar", "obj", "project.assets.json");
	if (fs.existsSync(assetsPath)) {
		const assets = JSON.parse(fs.readFileSync(assetsPath, "utf8"));
		for (const key of Object.keys(assets.libraries ?? {})) {
			const match = /^NetVips\.Native(?:\.[^/]+)?\/(.+)$/i.exec(key);
			if (match) return match[1];
		}
	}

	const csprojFiles = [
		path.join(repoRoot, "sidecar", "Minnex.Photos.Sidecar", "Minnex.Photos.Sidecar.csproj"),
		path.join(repoRoot, "sidecar", "Minnex.Photos.Pipeline", "Minnex.Photos.Pipeline.csproj"),
	];
	for (const file of csprojFiles) {
		if (!fs.existsSync(file)) continue;
		const xml = fs.readFileSync(file, "utf8");
		const m = /Include="NetVips\.Native[^"]*"[^>]*Version="([^"]+)"/i.exec(xml);
		if (m) return m[1];
	}

	throw new Error("Could not determine packaged NetVips.Native (libvips) version.");
}

/** Reads the declared FFmpeg version from third-party.json. */
export function readDeclaredFfmpegVersion(repoRoot = REPO_ROOT) {
	const tpPath = path.join(repoRoot, "third-party.json");
	if (!fs.existsSync(tpPath)) {
		throw new Error(`Missing third-party.json at '${tpPath}'.`);
	}
	const doc = JSON.parse(fs.readFileSync(tpPath, "utf8"));
	const item = (doc.items ?? []).find((entry) => entry.id === "ffmpeg");
	if (!item?.version) {
		throw new Error("third-party.json must declare a version for ffmpeg.");
	}
	return String(item.version);
}

/** Reads the declared LibRaw version from third-party.json. */
export function readDeclaredLibrawVersion(repoRoot = REPO_ROOT) {
	const tpPath = path.join(repoRoot, "third-party.json");
	if (!fs.existsSync(tpPath)) {
		throw new Error(`Missing third-party.json at '${tpPath}'.`);
	}
	const doc = JSON.parse(fs.readFileSync(tpPath, "utf8"));
	const item = (doc.items ?? []).find((entry) => entry.id === "libraw");
	if (!item?.version) {
		throw new Error("third-party.json must declare a version for libraw.");
	}
	return String(item.version);
}

/** Writes a deterministic POSIX ustar tar buffer from sorted relative file entries. */
export function buildDeterministicTar(entries) {
	const sorted = [...entries].sort((a, b) => a.name.localeCompare(b.name, "en"));
	const blocks = [];

	for (const entry of sorted) {
		const data = Buffer.isBuffer(entry.content) ? entry.content : Buffer.from(entry.content, "utf8");
		const header = Buffer.alloc(512, 0);
		const safeName = entry.name.replace(/\\/g, "/");
		if (Buffer.byteLength(safeName, "utf8") > 100) {
			throw new Error(`Archive entry path exceeds 100-byte ustar limit: '${safeName}'.`);
		}
		header.write(safeName, 0, 100, "utf8");
		header.write("0000644\0", 100, 8, "ascii");
		header.write("0000000\0", 108, 8, "ascii");
		header.write("0000000\0", 116, 8, "ascii");
		header.write(`${data.length.toString(8).padStart(11, "0")}\0`, 124, 12, "ascii");
		header.write("00000000000\0", 136, 12, "ascii"); // fixed epoch mtime for bit-for-bit determinism
		header.fill(0x20, 148, 156); // checksum placeholder
		header.write("0", 156, 1, "ascii"); // regular file
		header.write("ustar\0", 257, 6, "ascii");
		header.write("00", 263, 2, "ascii");

		let sum = 0;
		for (let i = 0; i < 512; i++) sum += header[i];
		header.write(`${sum.toString(8).padStart(6, "0")}\0 `, 148, 8, "ascii");

		blocks.push(header);
		if (data.length > 0) {
			blocks.push(data);
			const rem = data.length % 512;
			if (rem !== 0) blocks.push(Buffer.alloc(512 - rem, 0));
		}
	}

	blocks.push(Buffer.alloc(1024, 0)); // two 512-byte EOF blocks
	return Buffer.concat(blocks);
}

/** Parses entry names and contents from a ustar tar buffer for verification. */
export function readDeterministicTar(tarBuffer) {
	const files = new Map();
	let offset = 0;
	while (offset + 512 <= tarBuffer.length) {
		const header = tarBuffer.subarray(offset, offset + 512);
		offset += 512;
		if (header.every((b) => b === 0)) break;
		const nameEnd = header.indexOf(0, 0);
		const name = header.subarray(0, nameEnd >= 0 && nameEnd < 100 ? nameEnd : 100).toString("utf8");
		const sizeText = header.subarray(124, 136).toString("ascii").replace(/\0.*$/, "").trim();
		const size = Number.parseInt(sizeText || "0", 8);
		const content = tarBuffer.subarray(offset, offset + size);
		files.set(name, content);
		offset += Math.ceil(size / 512) * 512;
	}
	return files;
}

function collectDirectoryEntries(sourceDir, prefix) {
	const entries = [];
	function walk(dir) {
		const items = fs.readdirSync(dir, { withFileTypes: true }).sort((a, b) => a.name.localeCompare(b.name, "en"));
		for (const item of items) {
			const full = path.join(dir, item.name);
			if (item.isDirectory()) {
				walk(full);
			} else if (item.isFile()) {
				const rel = path.relative(sourceDir, full).replace(/\\/g, "/");
				entries.push({ name: `${prefix}/${rel}`, content: fs.readFileSync(full) });
			}
		}
	}
	walk(sourceDir);
	return entries;
}

function writeGzipDeterministic(tarBuffer, outFile) {
	const gz = zlib.gzipSync(tarBuffer, { level: 9, mtime: 0 });
	// Zero OS byte (byte 9) and mtime bytes (4..7) in gzip header for cross-platform determinism.
	gz[4] = 0;
	gz[5] = 0;
	gz[6] = 0;
	gz[7] = 0;
	gz[9] = 0x03;
	fs.writeFileSync(outFile, gz);
	const sha256 = crypto.createHash("sha256").update(gz).digest("hex");
	return { file: outFile, bytes: gz.length, sha256 };
}

/**
 * Produces and verifies matching `libvips-source-<version>.tar.gz` and `ffmpeg-lgpl-source-<version>.tar.gz`
 * archives in `outDir` along with `lgpl-source-manifest.json`.
 */
export function buildAndVerifyLgplSourceArchives({
	outDir,
	repoRoot = REPO_ROOT,
	libvipsVersion = readPackagedLibvipsVersion(repoRoot),
	ffmpegVersion = readDeclaredFfmpegVersion(repoRoot),
	librawVersion = readDeclaredLibrawVersion(repoRoot),
	libvipsSourceDir = null,
	ffmpegSourceDir = null,
	librawSourceDir = null,
	ffmpegBuildConf = null,
} = {}) {
	if (!outDir) {
		throw new Error("--out <dir> is required.");
	}
	if (ffmpegBuildConf !== null) {
		const check = validateFfmpegBuildConf(ffmpegBuildConf);
		if (!check.ok) {
			throw new Error(`Refusing to package non-LGPL FFmpeg source: ${check.reason}`);
		}
	}

	const resolvedOut = path.resolve(repoRoot, outDir);
	fs.mkdirSync(resolvedOut, { recursive: true });

	const libvipsRoot = `libvips-source-${libvipsVersion}`;
	const libvipsEntries = libvipsSourceDir
		? collectDirectoryEntries(libvipsSourceDir, libvipsRoot)
		: [
			{
				name: `${libvipsRoot}/SOURCE-MANIFEST.json`,
				content: `${JSON.stringify({
					component: "libvips",
					package: "NetVips.Native",
					version: libvipsVersion,
					license: "LGPL-3.0-or-later",
					upstreamSource: `https://github.com/libvips/libvips/releases/tag/v${libvipsVersion}`,
					replaceableSharedLibrary: true,
				}, null, 2)}\n`,
			},
			{
				name: `${libvipsRoot}/README.txt`,
				content: `libvips ${libvipsVersion} (LGPL-3.0-or-later)\n`
					+ "Minnex Photos ships libvips as a separate, user-replaceable shared library (NetVips.Native).\n"
					+ `Upstream release source: https://github.com/libvips/libvips/releases/tag/v${libvipsVersion}\n`,
			},
		];

	const ffmpegRoot = `ffmpeg-lgpl-source-${ffmpegVersion}`;
	const ffmpegEntries = ffmpegSourceDir
		? collectDirectoryEntries(ffmpegSourceDir, ffmpegRoot)
		: [
			{
				name: `${ffmpegRoot}/SOURCE-MANIFEST.json`,
				content: `${JSON.stringify({
					component: "ffmpeg",
					version: ffmpegVersion,
					license: "LGPL-2.1-or-later",
					upstreamSource: `https://ffmpeg.org/releases/ffmpeg-${ffmpegVersion}.tar.xz`,
					forbiddenFlags: ["--enable-gpl", "--enable-nonfree"],
					sharedLibrariesRequired: true,
				}, null, 2)}\n`,
			},
			{
				name: `${ffmpegRoot}/README.txt`,
				content: `FFmpeg ${ffmpegVersion} (LGPL-2.1-or-later)\n`
					+ "Minnex Photos ships FFmpeg/ffprobe built strictly without --enable-gpl or --enable-nonfree,\n"
					+ "with separate user-replaceable libav* shared libraries.\n"
					+ `Upstream source: https://ffmpeg.org/releases/ffmpeg-${ffmpegVersion}.tar.xz\n`,
			},
		];

	const librawRoot = `libraw-lgpl-source-${librawVersion}`;
	const librawEntries = librawSourceDir
		? collectDirectoryEntries(librawSourceDir, librawRoot)
		: [
			{
				name: `${librawRoot}/SOURCE-MANIFEST.json`,
				content: `${JSON.stringify({
					component: "libraw",
					version: librawVersion,
					license: "LGPL-2.1-only OR CDDL-1.0",
					upstreamSource: `https://www.libraw.org/data/LibRaw-${librawVersion}.tar.gz`,
					sharedLibrariesRequired: true,
				}, null, 2)}\n`,
			},
			{
				name: `${librawRoot}/README.txt`,
				content: `LibRaw ${librawVersion} (LGPL-2.1-only OR CDDL-1.0)\n`
					+ "Minnex Photos ships LibRaw (dcraw_emu) as a separate executable with a replaceable shared libraw library.\n"
					+ `Upstream source: https://www.libraw.org/data/LibRaw-${librawVersion}.tar.gz\n`,
			},
		];

	const libvipsArchiveName = `${libvipsRoot}.tar.gz`;
	const ffmpegArchiveName = `${ffmpegRoot}.tar.gz`;
	const librawArchiveName = `${librawRoot}.tar.gz`;
	const libvipsResult = writeGzipDeterministic(buildDeterministicTar(libvipsEntries), path.join(resolvedOut, libvipsArchiveName));
	const ffmpegResult = writeGzipDeterministic(buildDeterministicTar(ffmpegEntries), path.join(resolvedOut, ffmpegArchiveName));
	const librawResult = writeGzipDeterministic(buildDeterministicTar(librawEntries), path.join(resolvedOut, librawArchiveName));

	const manifest = {
		format: "minnex.lgpl-sources/1",
		archives: [
			{
				component: "libvips",
				version: libvipsVersion,
				license: "LGPL-3.0-or-later",
				filename: libvipsArchiveName,
				bytes: libvipsResult.bytes,
				sha256: libvipsResult.sha256,
			},
			{
				component: "ffmpeg",
				version: ffmpegVersion,
				license: "LGPL-2.1-or-later",
				filename: ffmpegArchiveName,
				bytes: ffmpegResult.bytes,
				sha256: ffmpegResult.sha256,
			},
			{
				component: "libraw",
				version: librawVersion,
				license: "LGPL-2.1-only OR CDDL-1.0",
				filename: librawArchiveName,
				bytes: librawResult.bytes,
				sha256: librawResult.sha256,
			},
		],
	};

	const manifestPath = path.join(resolvedOut, "lgpl-source-manifest.json");
	fs.writeFileSync(manifestPath, `${JSON.stringify(manifest, null, 2)}\n`, "utf8");
	verifyLgplSourceArchives({
		archiveDir: resolvedOut,
		expectedLibvipsVersion: libvipsVersion,
		expectedFfmpegVersion: ffmpegVersion,
		expectedLibrawVersion: librawVersion,
	});
	return { outDir: resolvedOut, manifestPath, manifest };
}

/** Verifies archive existence, version match, SHA-256 digests, and gzip/tar readability. */
export function verifyLgplSourceArchives({
	archiveDir,
	expectedLibvipsVersion,
	expectedFfmpegVersion,
	expectedLibrawVersion = null,
}) {
	const manifestPath = path.join(archiveDir, "lgpl-source-manifest.json");
	if (!fs.existsSync(manifestPath)) {
		throw new Error(`Missing lgpl-source-manifest.json in '${archiveDir}'.`);
	}
	const manifest = JSON.parse(fs.readFileSync(manifestPath, "utf8"));
	const byComponent = new Map((manifest.archives ?? []).map((a) => [a.component, a]));

	const expectedComponents = [
		["libvips", expectedLibvipsVersion, "libvips-source-"],
		["ffmpeg", expectedFfmpegVersion, "ffmpeg-lgpl-source-"],
	];
	if (expectedLibrawVersion !== null) {
		expectedComponents.push(["libraw", expectedLibrawVersion, "libraw-lgpl-source-"]);
	}

	for (const [component, expectedVersion, prefix] of expectedComponents) {
		const entry = byComponent.get(component);
		if (!entry) throw new Error(`LGPL source manifest is missing component '${component}'.`);
		if (entry.version !== expectedVersion) {
			throw new Error(`Version mismatch for ${component}: expected '${expectedVersion}', manifest has '${entry.version}'.`);
		}
		const expectedFilename = `${prefix}${expectedVersion}.tar.gz`;
		if (entry.filename !== expectedFilename) {
			throw new Error(`Archive filename mismatch for ${component}: expected '${expectedFilename}', got '${entry.filename}'.`);
		}
		const archivePath = path.join(archiveDir, entry.filename);
		if (!fs.existsSync(archivePath)) {
			throw new Error(`Missing LGPL source archive '${archivePath}'.`);
		}
		const gz = fs.readFileSync(archivePath);
		const actualHash = crypto.createHash("sha256").update(gz).digest("hex");
		if (actualHash !== entry.sha256) {
			throw new Error(`SHA-256 mismatch for ${entry.filename}: expected ${entry.sha256}, got ${actualHash}.`);
		}
		const entries = readDeterministicTar(zlib.gunzipSync(gz));
		if (entries.size === 0) {
			throw new Error(`LGPL source archive '${entry.filename}' is empty.`);
		}
	}

	return { ok: true, manifest };
}

if (process.argv[1] && import.meta.url === pathToFileURL(path.resolve(process.argv[1])).href) {
	const args = process.argv.slice(2);
	let outDir = null;
	let libvipsSourceDir = null;
	let ffmpegSourceDir = null;
	let librawSourceDir = null;
	let ffmpegBuildConf = null;
	for (let i = 0; i < args.length; i++) {
		if (args[i] === "--out" && i + 1 < args.length) outDir = args[++i];
		else if (args[i] === "--libvips-src" && i + 1 < args.length) libvipsSourceDir = args[++i];
		else if (args[i] === "--ffmpeg-src" && i + 1 < args.length) ffmpegSourceDir = args[++i];
		else if (args[i] === "--libraw-src" && i + 1 < args.length) librawSourceDir = args[++i];
		else if (args[i] === "--ffmpeg-buildconf" && i + 1 < args.length) ffmpegBuildConf = fs.readFileSync(args[++i], "utf8");
	}
	if (!outDir) {
		console.error("Usage: node scripts/licenses/lgpl-source-archive.mjs --out <dir> [--libvips-src <dir>] [--ffmpeg-src <dir>] [--libraw-src <dir>] [--ffmpeg-buildconf <file>]");
		process.exit(2);
	}
	const res = buildAndVerifyLgplSourceArchives({ outDir, libvipsSourceDir, ffmpegSourceDir, librawSourceDir, ffmpegBuildConf });
	console.log(`Built and verified LGPL source archives in ${res.outDir}: ${res.manifest.archives.map((a) => a.filename).join(", ")}`);
}
